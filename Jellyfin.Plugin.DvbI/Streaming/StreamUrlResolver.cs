using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvbI.Streaming;

/// <summary>
/// Checks internet streams and follows their redirects.
/// </summary>
public sealed class StreamUrlResolver
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<StreamUrlResolver> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamUrlResolver"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public StreamUrlResolver(IHttpClientFactory httpClientFactory, ILogger<StreamUrlResolver> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Requests the manifest and returns the URL after redirects. ffmpeg resolves relative segment URLs
    /// against the URL it was given, so it must get the final URL (e.g. ARD redirects to its CDN).
    /// Redirects are followed here because .NET refuses HTTPS to HTTP redirects. ARD redirects its HTTPS
    /// entry points to HTTP CDN URLs (for HbbTV devices); the CDN serves the same content over HTTPS, so
    /// a downgrade is first retried as HTTPS and only used as HTTP if that fails.
    /// </summary>
    /// <param name="url">Stream URL of the service list.</param>
    /// <param name="userAgent">User-Agent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The final URL, or null if the stream is not reachable.</returns>
    public async Task<Uri?> ResolveAsync(Uri url, string userAgent, CancellationToken cancellationToken)
    {
        const int MaxRedirects = 10;
        var current = url;
        Uri? downgradeFallback = null;
        var client = _httpClientFactory.CreateClient(NamedClient.Default);
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            int status;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                using var response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                status = (int)response.StatusCode;
                if (status is >= 300 and < 400 && response.Headers.Location is not null)
                {
                    var target = response.Headers.Location.IsAbsoluteUri
                        ? response.Headers.Location
                        : new Uri(response.RequestMessage?.RequestUri ?? current, response.Headers.Location);
                    downgradeFallback = null;
                    if (current.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp)
                    {
                        downgradeFallback = target;
                        target = new UriBuilder(target) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
                    }

                    current = target;
                    continue;
                }

                if (response.IsSuccessStatusCode)
                {
                    return response.RequestMessage?.RequestUri ?? current;
                }
            }
            catch (HttpRequestException ex) when (downgradeFallback is not null)
            {
                _logger.LogDebug(ex, "HTTPS variant {Url} failed", current);
                status = 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "DVB-I stream {Url} is not reachable", current);
                return null;
            }

            if (downgradeFallback is not null)
            {
                _logger.LogInformation("HTTPS variant of {Url} returned {Status}, using HTTP", downgradeFallback, status);
                current = downgradeFallback;
                downgradeFallback = null;
                continue;
            }

            _logger.LogWarning("DVB-I stream {Url} returned {Status}", current, status);
            return null;
        }

        _logger.LogWarning("DVB-I stream {Url} redirects too often", url);
        return null;
    }
}
