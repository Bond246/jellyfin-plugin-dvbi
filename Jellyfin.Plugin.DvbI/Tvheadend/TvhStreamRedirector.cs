using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.DvbI.Tvheadend;

/// <summary>
/// Gives open TVHeadend streams a local address (<c>/DvbI/Broadcast/{token}</c>) that redirects to a stream
/// URL with a new ticket on every request. TVHeadend tickets expire after a few minutes, while Jellyfin keeps
/// using the address of an open stream for further viewers and quality changes. Tokens are random and only
/// valid while the stream is open.
/// </summary>
public sealed class TvhStreamRedirector
{
    private readonly TvhClient _tvh;
    private readonly IServerApplicationHost _appHost;
    private readonly ConcurrentDictionary<string, (TvhSettings Settings, string ChannelUuid)> _streams = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="TvhStreamRedirector"/> class.
    /// </summary>
    /// <param name="tvh">TVHeadend client.</param>
    /// <param name="appHost">Server host, for the loopback URL.</param>
    public TvhStreamRedirector(TvhClient tvh, IServerApplicationHost appHost)
    {
        _tvh = tvh;
        _appHost = appHost;
    }

    /// <summary>
    /// Registers an open stream.
    /// </summary>
    /// <param name="settings">Connection settings.</param>
    /// <param name="channelUuid">TVHeadend channel UUID.</param>
    /// <returns>The local address and an action that invalidates it.</returns>
    internal (Uri Url, Action Release) Register(TvhSettings settings, string channelUuid)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _streams[token] = (settings, channelUuid);
        var url = new Uri(_appHost.GetApiUrlForLocalAccess(IPAddress.Loopback, false).TrimEnd('/') + "/DvbI/Broadcast/" + token);
        return (url, () => _streams.TryRemove(token, out _));
    }

    /// <summary>
    /// Requests a new ticket for an open stream.
    /// </summary>
    /// <param name="token">Stream token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>TVHeadend stream URL, or null if the token is unknown.</returns>
    /// <exception cref="HttpRequestException">TVHeadend did not issue a ticket.</exception>
    internal async Task<Uri?> GetStreamUrlAsync(string token, CancellationToken cancellationToken)
        => _streams.TryGetValue(token, out var stream)
            ? await _tvh.GetTicketUrlAsync(stream.Settings, stream.ChannelUuid, cancellationToken).ConfigureAwait(false)
            : null;
}
