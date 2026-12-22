using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvbI.Http;

/// <summary>
/// HTTP access to DVB-I metadata endpoints following TS 103 770 clause 4.3.2 (Cache-Control max-age,
/// If-Modified-Since) and 4.6.2 (User-Agent). Responses are cached on disk, so that a temporarily
/// unreachable server does not empty the channel list, and removed when they are no longer needed.
/// </summary>
public sealed class DvbIHttpClient : IDisposable
{
    /// <summary>
    /// DVB-I standard version announced in the User-Agent. German DVB-I service lists currently use A177r6 (schema v6).
    /// </summary>
    public const int StandardVersion = 6;

    /// <summary>
    /// Upper limit for metadata documents (service lists are a few MB, schedules much smaller).
    /// </summary>
    private const long MaxDocumentBytes = 32L * 1024 * 1024;

    /// <summary>
    /// Limits of the memory cache for responses that users request (see <see cref="GetTransientAsync"/>).
    /// </summary>
    private const int MaxTransientEntries = 100;
    private const int MaxTransientLength = 512 * 1024;

    private static readonly TimeSpan DefaultMaxAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan DefaultRetention = TimeSpan.FromDays(30);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan CleanupGrace = TimeSpan.FromDays(1);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<DvbIHttpClient> _logger;
    private readonly string? _cacheDirectory;
    private readonly ConcurrentDictionary<string, HttpCacheEntry> _transient = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _diskLock = new(1, 1);
    private DateTime _lastCleanupUtc = DateTime.MinValue;

    /// <summary>
    /// Initializes a new instance of the <see cref="DvbIHttpClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Jellyfin's HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public DvbIHttpClient(IHttpClientFactory httpClientFactory, ILogger<DvbIHttpClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DvbIHttpClient"/> class with its own cache directory (tests).
    /// </summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cacheDirectory">Cache directory.</param>
    internal DvbIHttpClient(IHttpClientFactory httpClientFactory, ILogger<DvbIHttpClient> logger, string cacheDirectory)
        : this(httpClientFactory, logger)
    {
        _cacheDirectory = cacheDirectory;
    }

    /// <summary>
    /// Gets the User-Agent value according to TS 103 770 clause 4.6.2.
    /// </summary>
    public static string UserAgent { get; } = string.Format(
        CultureInfo.InvariantCulture,
        "DVB-I/A177r{0} (;Jellyfin;DVB-I-Plugin;{1};;Jellyfin;)",
        StandardVersion,
        typeof(DvbIHttpClient).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");

    private string CacheDirectory => _cacheDirectory ?? Path.Combine(
        Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(),
        "http-cache");

    /// <summary>
    /// Gets a metadata document, honouring the cache rules of the specification.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="forceRefresh">Ignore max-age and revalidate with the server.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The document body.</returns>
    /// <exception cref="HttpRequestException">The server could not be reached and nothing is cached.</exception>
    public Task<string> GetStringAsync(string url, bool forceRefresh, CancellationToken cancellationToken)
        => GetStringAsync(url, forceRefresh, null, cancellationToken);

    /// <summary>
    /// Gets a metadata document with a specific User-Agent, for servers that only accept certain clients.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="forceRefresh">Ignore max-age and revalidate with the server.</param>
    /// <param name="userAgent">User-Agent, or null or empty for the standard one.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The document body.</returns>
    /// <exception cref="HttpRequestException">The server could not be reached and nothing is cached.</exception>
    public Task<string> GetStringAsync(string url, bool forceRefresh, string? userAgent, CancellationToken cancellationToken)
        => GetStringAsync(url, forceRefresh, DateTime.UtcNow + DefaultRetention, userAgent, cancellationToken);

    /// <summary>
    /// Gets a metadata document that is only useful for a limited time, e.g. the schedule of a day.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="forceRefresh">Ignore max-age and revalidate with the server.</param>
    /// <param name="keepUntilUtc">When the cached copy may be deleted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The document body.</returns>
    /// <exception cref="HttpRequestException">The server could not be reached and nothing is cached.</exception>
    public Task<string> GetStringAsync(string url, bool forceRefresh, DateTime keepUntilUtc, CancellationToken cancellationToken)
        => GetStringAsync(url, forceRefresh, keepUntilUtc, null, cancellationToken);

    private async Task<string> GetStringAsync(string url, bool forceRefresh, DateTime keepUntilUtc, string? userAgent, CancellationToken cancellationToken)
    {
        var cached = await ReadCacheAsync(url, cancellationToken).ConfigureAwait(false);
        if (cached is not null && !forceRefresh && cached.ExpiresUtc > DateTime.UtcNow)
        {
            return cached.Body;
        }

        try
        {
            var entry = await FetchAsync(url, cached, userAgent, cancellationToken).ConfigureAwait(false);
            await StoreAsync(url, entry, keepUntilUtc, cancellationToken).ConfigureAwait(false);
            return entry.Body;
        }
        catch (Exception ex) when (cached is not null && ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Fetching {Url} failed, using cached copy", url);
            KeepCacheFile(url, keepUntilUtc);
            return cached.Body;
        }
    }

    /// <summary>
    /// Gets a document requested by a user. Users choose the parameters, so these responses are kept only in
    /// a small memory cache and never on disk.
    /// </summary>
    /// <param name="url">Absolute URL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The document body.</returns>
    /// <exception cref="HttpRequestException">The server could not be reached.</exception>
    public async Task<string> GetTransientAsync(string url, CancellationToken cancellationToken)
    {
        if (_transient.TryGetValue(url, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
        {
            return cached.Body;
        }

        var entry = await FetchAsync(url, null, null, cancellationToken).ConfigureAwait(false);
        if (entry.Body.Length <= MaxTransientLength)
        {
            if (_transient.Count >= MaxTransientEntries)
            {
                foreach (var old in _transient.OrderBy(e => e.Value.ExpiresUtc).Take(MaxTransientEntries / 2).Select(e => e.Key).ToList())
                {
                    _transient.TryRemove(old, out _);
                }
            }

            _transient[url] = entry;
        }

        return entry.Body;
    }

    /// <inheritdoc />
    public void Dispose() => _diskLock.Dispose();

    /// <summary>
    /// Removes characters that are not allowed in a header value, e.g. line breaks from copying.
    /// </summary>
    private static string? CleanUserAgent(string? value)
    {
        var clean = string.Concat((value ?? string.Empty).Where(c => c is >= ' ' and <= '~')).Trim();
        return clean.Length == 0 ? null : clean;
    }

    /// <summary>
    /// Fetches a document, or confirms the cached copy (304).
    /// </summary>
    private async Task<HttpCacheEntry> FetchAsync(string url, HttpCacheEntry? cached, string? userAgent, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", CleanUserAgent(userAgent) ?? UserAgent);
        if (cached?.LastModified is not null)
        {
            request.Headers.IfModifiedSince = cached.LastModified;
        }

        using var response = await _httpClientFactory.CreateClient(NamedClient.Default)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        var expires = DateTime.UtcNow + (response.Headers.CacheControl?.MaxAge ?? DefaultMaxAge);
        if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
        {
            return cached with { ExpiresUtc = expires };
        }

        response.EnsureSuccessStatusCode();
        var body = await LimitedContentReader.ReadAsync(response.Content, MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
        return new HttpCacheEntry(body, response.Content.Headers.LastModified, expires);
    }

    private string CacheFile(string url)
        => Path.Combine(CacheDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..32] + ".json");

    private async Task<HttpCacheEntry?> ReadCacheAsync(string url, CancellationToken cancellationToken)
    {
        var file = CacheFile(url);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            var stream = File.OpenRead(file);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync<HttpCacheEntry>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable cache file {File}", file);
            return null;
        }
    }

    /// <summary>
    /// Writes a cache file. Its modification time is set to the time until which it is needed, so the cleanup
    /// does not have to read the files.
    /// </summary>
    private async Task StoreAsync(string url, HttpCacheEntry entry, DateTime keepUntilUtc, CancellationToken cancellationToken)
    {
        await _diskLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var file = CacheFile(url);
            var temporary = file + ".tmp";
            var stream = File.Create(temporary);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, entry, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            File.SetLastWriteTimeUtc(temporary, keepUntilUtc);
            File.Move(temporary, file, true);
            RemoveOutdatedFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write cache for {Url}", url);
        }
        finally
        {
            _diskLock.Release();
        }
    }

    /// <summary>
    /// Keeps a copy that replaces an unavailable server, however long the outage lasts.
    /// </summary>
    private void KeepCacheFile(string url, DateTime keepUntilUtc)
    {
        try
        {
            File.SetLastWriteTimeUtc(CacheFile(url), keepUntilUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not extend the cached copy of {Url}", url);
        }
    }

    private void RemoveOutdatedFiles()
    {
        var now = DateTime.UtcNow;
        if (now - _lastCleanupUtc < CleanupInterval)
        {
            return;
        }

        _lastCleanupUtc = now;
        var removed = 0;
        foreach (var file in new DirectoryInfo(CacheDirectory).EnumerateFiles().Where(f => f.LastWriteTimeUtc < now - CleanupGrace).ToList())
        {
            file.Delete();
            removed++;
        }

        _logger.LogDebug("Removed {Count} outdated files from the DVB-I cache", removed);
    }
}
