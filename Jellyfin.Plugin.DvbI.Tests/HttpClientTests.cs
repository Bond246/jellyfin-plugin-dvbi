using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.DvbI.Tests;

public sealed class HttpClientTests : IDisposable
{
    private const string Url = "https://lists.example.org/list.xml";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "dvbi-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    private DvbIHttpClient Client(StubHttp http) => new(http, NullLogger<DvbIHttpClient>.Instance, _directory);

    private static HttpResponseMessage WithMaxAge(HttpResponseMessage response, int seconds)
    {
        response.Headers.TryAddWithoutValidation("Cache-Control", "max-age=" + seconds);
        return response;
    }

    [Fact]
    public async Task UsesTheDiskCacheUntilMaxAge()
    {
        var http = new StubHttp(_ => WithMaxAge(StubHttp.Text("one"), 600));
        using (var client = Client(http))
        {
            Assert.Equal("one", await client.GetStringAsync(Url, false, CancellationToken.None));
        }

        using var restarted = Client(http);
        Assert.Equal("one", await restarted.GetStringAsync(Url, false, CancellationToken.None));
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task RevalidatesWithIfModifiedSince()
    {
        var modified = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var http = new StubHttp(r =>
        {
            if (r.Headers.IfModifiedSince is not null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }

            var response = WithMaxAge(StubHttp.Text("one"), 0);
            response.Content.Headers.LastModified = modified;
            return response;
        });
        using var client = Client(http);
        await client.GetStringAsync(Url, false, CancellationToken.None);
        Assert.Equal("one", await client.GetStringAsync(Url, false, CancellationToken.None));
        Assert.Equal(modified, http.Requests[1].Headers.IfModifiedSince);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(" Example-Client/1.0\r\n", "Example-Client/1.0")]
    public async Task UsesTheConfiguredUserAgent(string? configured, string? expected)
    {
        var http = new StubHttp(_ => StubHttp.Text("one"));
        using var client = Client(http);
        await client.GetStringAsync(Url, false, configured, CancellationToken.None);
        Assert.Equal(expected ?? DvbIHttpClient.UserAgent, http.Requests[0].Headers.NonValidated["User-Agent"].ToString());
    }

    [Fact]
    public async Task FallsBackToTheCachedCopy()
    {
        var fail = false;
        var http = new StubHttp(_ => fail ? new HttpResponseMessage(HttpStatusCode.BadGateway) : StubHttp.Text("one"));
        using var client = Client(http);
        await client.GetStringAsync(Url, false, CancellationToken.None);
        fail = true;
        Assert.Equal("one", await client.GetStringAsync(Url, true, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(Url + "?other", false, CancellationToken.None));
    }

    [Fact]
    public async Task RemovesOutdatedFiles()
    {
        var http = new StubHttp(r => StubHttp.Text(r.RequestUri!.Query));
        using (var client = Client(http))
        {
            await client.GetStringAsync(Url + "?past", false, DateTime.UtcNow.AddDays(-3), CancellationToken.None);
            await client.GetStringAsync(Url + "?future", false, DateTime.UtcNow.AddDays(3), CancellationToken.None);
        }

        // The cleanup runs with the first write after a start.
        using var restarted = Client(http);
        await restarted.GetStringAsync(Url + "?new", false, CancellationToken.None);
        Assert.Equal(2, Directory.GetFiles(_directory).Length);
        http.Requests.Clear();
        await restarted.GetStringAsync(Url + "?future", false, CancellationToken.None);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task KeepsOldCopiesWhileTheServerFails()
    {
        var fail = false;
        var http = new StubHttp(r => fail && r.RequestUri!.Query.Length == 0 ? new HttpResponseMessage(HttpStatusCode.Forbidden) : StubHttp.Text("one"));
        using (var client = Client(http))
        {
            await client.GetStringAsync(Url, false, CancellationToken.None);
        }

        // A file as written by versions up to 1.0.1: the modification time is in the past.
        File.SetLastWriteTimeUtc(Directory.GetFiles(_directory).Single(), DateTime.UtcNow.AddDays(-40));
        fail = true;
        using var restarted = Client(http);
        Assert.Equal("one", await restarted.GetStringAsync(Url, true, CancellationToken.None));
        await restarted.GetStringAsync(Url + "?triggers-cleanup", false, CancellationToken.None);
        Assert.Equal("one", await restarted.GetStringAsync(Url, true, CancellationToken.None));
    }

    [Fact]
    public async Task TransientResponsesStayOffTheDiskAndAreLimited()
    {
        var http = new StubHttp(_ => StubHttp.Text("one"));
        using var client = Client(http);
        await client.GetTransientAsync(Url, CancellationToken.None);
        await client.GetTransientAsync(Url, CancellationToken.None);
        Assert.Single(http.Requests);

        foreach (var i in Enumerable.Range(0, 250))
        {
            await client.GetTransientAsync(Url + "?" + i, CancellationToken.None);
        }

        await client.GetTransientAsync(Url, CancellationToken.None);
        Assert.Equal(252, http.Requests.Count);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task StopsReadingAtTheSizeLimit()
    {
        // No Content-Length, endless body: only a streaming limit can stop this.
        using var endless = new EndlessStream();
        using var content = new StreamContent(endless);
        await Assert.ThrowsAsync<HttpRequestException>(() => LimitedContentReader.ReadAsync(content, 1_000_000, CancellationToken.None));
        Assert.InRange(endless.BytesRead, 1_000_000, 2_000_000);
    }

    [Fact]
    public async Task SizeLimitAppliesBeforeBuffering()
    {
        using var endless = new EndlessStream();
        var http = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(endless) });
        using var client = Client(http);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync(Url, false, CancellationToken.None));
        Assert.InRange(endless.BytesRead, 32L * 1024 * 1024, 34L * 1024 * 1024);
    }
}
