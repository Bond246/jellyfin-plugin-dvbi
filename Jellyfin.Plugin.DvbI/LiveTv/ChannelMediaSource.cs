using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.DvbI.Configuration;
using Jellyfin.Plugin.DvbI.Model;
using Jellyfin.Plugin.DvbI.ServiceLists;
using Jellyfin.Plugin.DvbI.Tvheadend;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.DvbI.LiveTv;

/// <summary>
/// Creates the Jellyfin media sources of DVB-I channels, one per delivery path.
/// </summary>
internal static class ChannelMediaSource
{
    /// <summary>
    /// Analysis time for broadcast streams: DVB-T2 uses HEVC, and a stream joined between key frames needs
    /// more than Jellyfin's default 3 s to probe.
    /// </summary>
    public const int BroadcastAnalyzeDurationMs = 6000;

    private const int DefaultFallbackBitrate = 30_000_000;
    private const string ProbeCacheVersion = "v2";

    /// <summary>
    /// User-Agent for media requests, the same browser-like default as Jellyfin's M3U tuner, because
    /// broadcaster CDNs target browsers and HbbTV devices rather than DVB-I metadata clients.
    /// </summary>
    private const string DefaultStreamUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36";

    /// <summary>
    /// Creates the media source of a delivery path.
    /// </summary>
    /// <param name="tuner">Tuner.</param>
    /// <param name="channel">Channel.</param>
    /// <param name="url">Address ffmpeg reads.</param>
    /// <param name="playable">Delivery path.</param>
    /// <returns>The media source.</returns>
    public static MediaSourceInfo Create(TunerHostInfo tuner, TunerChannel channel, Uri url, PlayableInstance playable)
    {
        var isRadio = channel.Info.ChannelType == ChannelType.Radio;
        var streams = new List<MediaStream>();
        if (!isRadio)
        {
            streams.Add(new MediaStream { Type = MediaStreamType.Video, Index = -1, IsInterlaced = false });
        }

        streams.Add(new MediaStream { Type = MediaStreamType.Audio, Index = -1 });

        var mediaSource = new MediaSourceInfo
        {
            Id = Id(channel, playable),
            Name = Name(playable),
            Path = url.AbsoluteUri,
            Protocol = MediaProtocol.Http,
            MediaStreams = streams,
            RequiresOpening = true,
            RequiresClosing = true,
            IsInfiniteStream = true,
            IsRemote = true,
            SupportsDirectPlay = false,
            SupportsDirectStream = true,
            SupportsTranscoding = true,
            RequiredHttpHeaders = new Dictionary<string, string> { ["User-Agent"] = UserAgent(tuner) },
            UseMostCompatibleTranscodingProfile = !tuner.AllowFmp4TranscodingContainer,
            FallbackMaxStreamingBitrate = tuner.FallbackMaxStreamingBitrate > 0 ? tuner.FallbackMaxStreamingBitrate : DefaultFallbackBitrate
        };
        mediaSource.InferTotalBitrate();
        return mediaSource;
    }

    /// <summary>
    /// Display name of the delivery path, shown by Jellyfin as media source name (e.g. in the playback
    /// info), so users can see whether a channel runs over broadcast or the internet.
    /// </summary>
    /// <param name="playable">Playable instance.</param>
    /// <returns>E.g. "DVB-T2 (TVHeadend)" or "Internet (DASH)".</returns>
    public static string Name(PlayableInstance playable)
    {
        if (playable.Tvheadend is { } tvh)
        {
            var system = tvh.DeliverySystem ?? tvh.Delivery switch
            {
                DeliveryKind.DvbT => "DVB-T",
                DeliveryKind.DvbS => "DVB-S",
                DeliveryKind.DvbC => "DVB-C",
                _ => "Broadcast"
            };
            return system + " (TVHeadend)";
        }

        return playable.Instance.Delivery switch
        {
            DeliveryKind.Dash => "Internet (DASH)",
            DeliveryKind.Hls => "Internet (HLS)",
            _ => "Internet"
        };
    }

    /// <summary>
    /// Media source id of one delivery path. Jellyfin caches the probe result of a live stream per media
    /// source id forever, so the id covers everything that changes the delivered stream (instance URL or
    /// TVHeadend service, DASH preparation, probe settings).
    /// </summary>
    /// <param name="channel">Channel.</param>
    /// <param name="playable">Delivery path.</param>
    /// <returns>The id.</returns>
    public static string Id(TunerChannel channel, PlayableInstance playable)
    {
        var rewrite = playable.Instance.Delivery == DeliveryKind.Dash && (Plugin.Instance?.Configuration.EnableDashRewrite ?? true);
        // Version 2: before per-path media sources a fallback could store the probe of another path under
        // this id (H.264 internet stream cached for the HEVC broadcast path); a new id forces a fresh probe.
        var key = ProbeCacheVersion + "|" + (playable.Tvheadend is { } tvh
            ? "tvheadend|" + tvh.Uuid + "|probe" + BroadcastAnalyzeDurationMs.ToString(CultureInfo.InvariantCulture)
            : playable.Instance.Uri + "|" + playable.Instance.Delivery + "|" + (rewrite ? "rewrite" : "plain"));
        return channel.Info.Id + "_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
    }

    /// <summary>
    /// Path of a delivery path before the stream is opened (informational; broadcast instances use the
    /// TVHeadend service stream address without credentials).
    /// </summary>
    /// <param name="playable">Delivery path.</param>
    /// <returns>The address.</returns>
    public static Uri PathOf(PlayableInstance playable)
    {
        if (playable.Tvheadend is { } tvh && TvhSettings.From(Plugin.Instance?.Configuration ?? new PluginConfiguration()) is { } settings)
        {
            return new Uri(settings.BaseUrl, "stream/service/" + tvh.Uuid);
        }

        return playable.Instance.Uri ?? new Uri("about:blank");
    }

    /// <summary>
    /// User-Agent for the media requests of a tuner.
    /// </summary>
    /// <param name="tuner">Tuner.</param>
    /// <returns>The configured value or the default.</returns>
    public static string UserAgent(TunerHostInfo tuner)
        => string.IsNullOrWhiteSpace(tuner.UserAgent) ? DefaultStreamUserAgent : tuner.UserAgent;
}
