using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Configuration;
using Jellyfin.Plugin.DvbI.Model;
using Jellyfin.Plugin.DvbI.Parsing;
using Jellyfin.Plugin.DvbI.ServiceLists;
using Jellyfin.Plugin.DvbI.Streaming;
using Jellyfin.Plugin.DvbI.Tvheadend;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvbI.LiveTv;

/// <summary>
/// Jellyfin tuner type "dvbi". Every enabled service list of the plugin configuration is one tuner;
/// <see cref="TunerHostInfo.Url"/> holds the <see cref="ServiceListSource.Id"/>.
/// </summary>
public sealed class DvbITunerHost : ITunerHost, IConfigurableTunerHost, IDisposable
{
    /// <summary>
    /// Tuner type id.
    /// </summary>
    public const string TunerType = "dvbi";

    private const string ChannelIdPrefix = TunerType + "_";

    /// <summary>
    /// How long channels are used that were built while TVHeadend was not available.
    /// </summary>
    private static readonly TimeSpan TvheadendRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IConfigurationManager _configurationManager;
    private readonly ServiceListProvider _serviceLists;
    private readonly StreamUrlResolver _urlResolver;
    private readonly BroadcastMatcher _broadcast;
    private readonly IStreamPreparer _streamPreparer;
    private readonly TvhClient _tvh;
    private readonly ILogger<DvbITunerHost> _logger;
    private readonly TvhStreamRedirector _tvhRedirector;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (List<TunerChannel> Channels, DateTime ReloadAfterUtc)> _channels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="DvbITunerHost"/> class.
    /// </summary>
    /// <param name="configurationManager">Server configuration.</param>
    /// <param name="serviceLists">Service list provider.</param>
    /// <param name="urlResolver">Resolves internet stream URLs.</param>
    /// <param name="broadcast">Finds TVHeadend services.</param>
    /// <param name="dashProxy">DASH manifest proxy.</param>
    /// <param name="tvh">TVHeadend client.</param>
    /// <param name="tvhRedirector">Stream addresses for TVHeadend channels.</param>
    /// <param name="logger">Logger.</param>
    public DvbITunerHost(
        IConfigurationManager configurationManager,
        ServiceListProvider serviceLists,
        StreamUrlResolver urlResolver,
        BroadcastMatcher broadcast,
        DashManifestProxy dashProxy,
        TvhClient tvh,
        TvhStreamRedirector tvhRedirector,
        ILogger<DvbITunerHost> logger)
    {
        _configurationManager = configurationManager;
        _serviceLists = serviceLists;
        _urlResolver = urlResolver;
        _broadcast = broadcast;
        _streamPreparer = dashProxy;
        _tvh = tvh;
        _tvhRedirector = tvhRedirector;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "DVB-I";

    /// <inheritdoc />
    public string Type => TunerType;

    /// <inheritdoc />
    public bool IsSupported => true;

    private static PluginConfiguration PluginConfig => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <summary>
    /// Drops the channel cache, e.g. after the plugin configuration changed.
    /// </summary>
    public void ClearCache() => _channels.Clear();

    /// <inheritdoc />
    public void Dispose() => _loadLock.Dispose();

    /// <inheritdoc />
    public async Task<List<ChannelInfo>> GetChannels(bool enableCache, CancellationToken cancellationToken)
    {
        var result = new List<ChannelInfo>();
        foreach (var tuner in GetTuners())
        {
            var channels = await GetTunerChannelsAsync(tuner, !enableCache, cancellationToken).ConfigureAwait(false);
            result.AddRange(channels.Select(c => c.Info));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken)
    {
        var found = await FindChannelAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (found is null)
        {
            return [];
        }

        // One media source per delivery path ("DVB-T2 (TVHeadend)", "Internet (DASH)", ...): Jellyfin caches
        // stream probes per media source, so each path needs its own id, and users see and can pick the path.
        var (tuner, channel) = found.Value;
        return channel.Lineup.Instances.Select(p => ChannelMediaSource.Create(tuner, channel, ChannelMediaSource.PathOf(p), p)).ToList();
    }

    /// <inheritdoc />
    public async Task<ILiveStream> GetChannelStream(string channelId, string streamId, IList<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        var found = await FindChannelAsync(channelId, cancellationToken).ConfigureAwait(false)
            ?? throw new LiveTvConflictException("Unknown DVB-I channel " + channelId);
        var (tuner, channel) = found;

        // The requested path first, then the others in DVB-I priority order (TS 103 770 clause 5.2.12:
        // fall back to lower priority instances on errors, e.g. no free tuner).
        var requested = channel.Lineup.Instances.FirstOrDefault(p => string.Equals(ChannelMediaSource.Id(channel, p), streamId, StringComparison.OrdinalIgnoreCase));
        var candidates = requested is null
            ? channel.Lineup.Instances
            : channel.Lineup.Instances.Where(p => p != requested).Prepend(requested).ToList();

        foreach (var playable in candidates)
        {
            var stream = await OpenInstanceAsync(tuner, channel, playable, streamId, cancellationToken).ConfigureAwait(false);
            if (stream is null)
            {
                continue;
            }

            if (requested is not null && playable != requested)
            {
                // Jellyfin keys its probe cache by the requested media source. A different path delivers
                // different codecs (e.g. H.264 internet stream instead of HEVC broadcast), so skip the cached
                // probe instead of overwriting the requested path's entry.
                _logger.LogInformation("DVB-I {Service}: {Requested} not available, using {Actual}", channel.Lineup.Service.Name, ChannelMediaSource.Name(requested), ChannelMediaSource.Name(playable));
                stream.MediaSource.Id = streamId;
                stream.MediaSource.SupportsProbing = false;
            }

            return stream;
        }

        throw new LiveTvConflictException("No DVB-I service instance of " + channel.Lineup.Service.Name + " is reachable");
    }

    private async Task<DvbILiveStream?> OpenInstanceAsync(TunerHostInfo tuner, TunerChannel channel, PlayableInstance playable, string streamId, CancellationToken cancellationToken)
    {
        if (playable.IsBroadcast)
        {
            return await OpenBroadcastAsync(tuner, channel, playable, streamId, cancellationToken).ConfigureAwait(false);
        }

        var instance = playable.Instance;
        var url = await _urlResolver.ResolveAsync(instance.Uri!, ChannelMediaSource.UserAgent(tuner), cancellationToken).ConfigureAwait(false);
        if (url is null)
        {
            return null;
        }

        var prepared = _streamPreparer.Prepare(instance.Delivery, url, ChannelMediaSource.UserAgent(tuner));
        _logger.LogInformation("Opening DVB-I {Service} via {Delivery} {Url}{Proxy}", channel.Lineup.Service.Name, instance.Delivery, url, prepared.IsLocal ? " (manifest proxy)" : string.Empty);
        var mediaSource = ChannelMediaSource.Create(tuner, channel, prepared.InputUrl, playable);
        mediaSource.IsRemote = !prepared.IsLocal;

        // ffmpeg's DASH demuxer never waits for the live edge: reading faster than real time it requests
        // segments that do not exist yet and skips them. Reading at native frame rate (-re) keeps it at the
        // distance set by the manifest preparation. HLS is paced by ffmpeg's HLS demuxer itself.
        mediaSource.ReadAtNativeFramerate = instance.Delivery == DeliveryKind.Dash;
        return new DvbILiveStream(mediaSource, tuner.Id, prepared.Release) { OriginalStreamId = streamId };
    }

    /// <summary>
    /// Gets all DVB-I channels with their service data, for the client API.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Channels of all DVB-I tuners.</returns>
    internal async Task<List<ChannelDetails>> GetChannelDetailsAsync(CancellationToken cancellationToken)
    {
        var result = new List<ChannelDetails>();
        foreach (var tuner in GetTuners())
        {
            var source = FindSource(tuner);
            var channels = await GetTunerChannelsAsync(tuner, false, cancellationToken).ConfigureAwait(false);
            result.AddRange(channels.Select(c => new ChannelDetails(c.Info, c.Lineup, c.List, source?.Name ?? string.Empty, source?.Url ?? string.Empty)));
        }

        return result;
    }

    /// <summary>
    /// Gets the DVB-I service behind a Jellyfin channel, for the programme guide.
    /// </summary>
    /// <param name="channelId">Jellyfin channel id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The service list and service, or null if the channel is unknown.</returns>
    internal async Task<(ServiceList List, DvbIService Service)?> GetServiceAsync(string channelId, CancellationToken cancellationToken)
    {
        var found = await FindChannelAsync(channelId, cancellationToken).ConfigureAwait(false);
        return found is null ? null : (found.Value.Channel.List, found.Value.Channel.Lineup.Service);
    }

    /// <inheritdoc />
    public Task<List<TunerHostInfo>> DiscoverDevices(int discoveryDurationMs, CancellationToken cancellationToken)
        => Task.FromResult(new List<TunerHostInfo>());

    /// <inheritdoc />
    public Task Validate(TunerHostInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (FindSource(info) is null)
        {
            throw new ArgumentException("DVB-I tuners are managed on the DVB-I plugin settings page.");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds a stable Jellyfin channel id for a service of a list.
    /// </summary>
    /// <param name="sourceId">Service list source id.</param>
    /// <param name="serviceId">Service UniqueIdentifier.</param>
    /// <returns>The channel id.</returns>
    internal static string GetChannelId(string sourceId, string serviceId)
        => ChannelIdPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId + "|" + serviceId)))[..32];

    private static ServiceListSource? FindSource(TunerHostInfo tuner)
        => PluginConfig.ServiceLists.FirstOrDefault(s => s.Enabled && string.Equals(s.Id, tuner.Url, StringComparison.Ordinal));

    private IEnumerable<TunerHostInfo> GetTuners()
        => _configurationManager.GetConfiguration<LiveTvOptions>("livetv").TunerHosts
            .Where(t => string.Equals(t.Type, TunerType, StringComparison.OrdinalIgnoreCase));

    private async Task<List<TunerChannel>> GetTunerChannelsAsync(TunerHostInfo tuner, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && CachedChannels(tuner) is { } cached)
        {
            return cached;
        }

        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request may have loaded the channels in the meantime.
            return (forceRefresh ? null : CachedChannels(tuner))
                ?? await LoadTunerChannelsAsync(tuner, forceRefresh, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private List<TunerChannel>? CachedChannels(TunerHostInfo tuner)
        => _channels.TryGetValue(tuner.Id, out var cached) && DateTime.UtcNow < cached.ReloadAfterUtc ? cached.Channels : null;

    private async Task<List<TunerChannel>> LoadTunerChannelsAsync(TunerHostInfo tuner, bool forceRefresh, CancellationToken cancellationToken)
    {
        var source = FindSource(tuner);
        if (source is null)
        {
            _logger.LogWarning("DVB-I tuner {Tuner} has no enabled service list in the plugin configuration", tuner.FriendlyName);
            return [];
        }

        try
        {
            var list = await _serviceLists.GetServiceListAsync(source.Url, forceRefresh, source.UserAgent, cancellationToken).ConfigureAwait(false);
            var (broadcast, complete) = await _broadcast.ResolveAsync(list, forceRefresh, cancellationToken).ConfigureAwait(false);
            var lineup = ChannelLineup.Build(list, NullIfEmpty(source.RegionId), source.ChannelNumberOffset, PluginConfig.PreferHls, broadcast);
            var channels = lineup.Select(c => new TunerChannel(c, ToChannelInfo(tuner, source, c), list)).ToList();
            _channels[tuner.Id] = (channels, complete ? DateTime.MaxValue : DateTime.UtcNow + TvheadendRetryDelay);
            _logger.LogInformation("DVB-I list {List} region {Region}: {Count} channels", source.Name, source.RegionName, channels.Count);
            return channels;
        }
        catch (Exception ex) when (ex is HttpRequestException or DvbIParseException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Loading DVB-I service list {Url} failed", source.Url);
            return _channels.TryGetValue(tuner.Id, out var previous) ? previous.Channels : [];
        }
    }

    private async Task<(TunerHostInfo Tuner, TunerChannel Channel)?> FindChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(channelId) || !channelId.StartsWith(ChannelIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        foreach (var tuner in GetTuners())
        {
            var channels = await GetTunerChannelsAsync(tuner, false, cancellationToken).ConfigureAwait(false);
            var channel = channels.FirstOrDefault(c => string.Equals(c.Info.Id, channelId, StringComparison.OrdinalIgnoreCase));
            if (channel is not null)
            {
                return (tuner, channel);
            }
        }

        return null;
    }

    private static ChannelInfo ToChannelInfo(TunerHostInfo tuner, ServiceListSource source, LineupChannel channel)
        => new()
        {
            Id = GetChannelId(source.Id, channel.Service.UniqueIdentifier),
            TunerChannelId = channel.Service.UniqueIdentifier,
            TunerHostId = tuner.Id,
            Name = channel.Service.Name,
            CallSign = channel.Service.Name,
            Number = channel.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ChannelType = channel.Service.Kind == DvbIServiceKind.Radio ? ChannelType.Radio : ChannelType.TV,
            ChannelGroup = channel.Service.ProviderName,
            ImageUrl = channel.Service.LogoUrl,
            HasImage = channel.Service.LogoUrl is not null,
            Path = ChannelMediaSource.PathOf(channel.Instances[0]).AbsoluteUri,
            Tags = []
        };

    private async Task<DvbILiveStream?> OpenBroadcastAsync(TunerHostInfo tuner, TunerChannel channel, PlayableInstance playable, string streamId, CancellationToken cancellationToken)
    {
        var tvhService = playable.Tvheadend!;
        var settings = TvhSettings.From(PluginConfig);
        if (settings is null || tvhService.ChannelUuid is null)
        {
            return null;
        }

        Uri url;
        try
        {
            url = await _tvh.GetTicketUrlAsync(settings, tvhService.ChannelUuid, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "TVHeadend did not issue a stream ticket for {Service}", tvhService.Name);
            return null;
        }

        // TVHeadend answers with an error when no tuner is free; then fall back to the next instance.
        if (!await _tvh.StreamAvailableAsync(settings, url, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        _logger.LogInformation("Opening DVB-I {Service} via TVHeadend {Delivery} \"{TvhService}\"", channel.Lineup.Service.Name, tvhService.Delivery, tvhService.Name);

        // The ticket just used expires after a few minutes, but Jellyfin opens the address again for further
        // viewers and quality changes. So it gets a local address that redirects to a new ticket every time.
        var (localUrl, release) = _tvhRedirector.Register(settings, tvhService.ChannelUuid);
        var mediaSource = ChannelMediaSource.Create(tuner, channel, localUrl, playable);
        mediaSource.Container = "ts";
        mediaSource.IsRemote = false;
        mediaSource.ReadAtNativeFramerate = false;
        mediaSource.AnalyzeDurationMs = ChannelMediaSource.BroadcastAnalyzeDurationMs;
        return new DvbILiveStream(mediaSource, tuner.Id, release) { OriginalStreamId = streamId };
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
