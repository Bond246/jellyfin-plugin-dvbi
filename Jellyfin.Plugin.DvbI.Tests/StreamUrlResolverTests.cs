using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Streaming;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.DvbI.Tests;

public class StreamUrlResolverTests
{
    private static readonly Uri Start = new("https://live.example.org/a.mpd");

    private static HttpResponseMessage RedirectTo(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Found);
        response.Headers.Location = new Uri(url, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static Task<Uri?> Resolve(StubHttp http)
        => new StreamUrlResolver(http, NullLogger<StreamUrlResolver>.Instance).ResolveAsync(Start, "agent", CancellationToken.None);

    [Theory]
    [InlineData(true, "https://cdn.example.org/b.mpd")]
    [InlineData(false, "http://cdn.example.org/b.mpd")]
    public async Task PrefersHttpsAfterADowngradeRedirect(bool httpsWorks, string expected)
    {
        var http = new StubHttp(r => r.RequestUri!.Host == "live.example.org"
            ? RedirectTo("http://cdn.example.org/b.mpd")
            : r.RequestUri.Scheme == "https" && !httpsWorks ? new HttpResponseMessage(HttpStatusCode.NotFound) : StubHttp.Text("ok"));
        Assert.Equal(expected, (await Resolve(http))!.AbsoluteUri);
        Assert.All(http.Requests, r => Assert.Equal("agent", r.Headers.UserAgent.ToString()));
    }

    [Fact]
    public async Task FollowsRelativeRedirects()
        => Assert.Equal("https://live.example.org/c/d.mpd", (await Resolve(new StubHttp(r => r.RequestUri == Start ? RedirectTo("/c/d.mpd") : StubHttp.Text("ok"))))!.AbsoluteUri);

    [Fact]
    public async Task GivesUpOnErrorsAndLoops()
    {
        Assert.Null(await Resolve(new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var loop = new StubHttp(_ => RedirectTo("https://live.example.org/a.mpd"));
        Assert.Null(await Resolve(loop));
        Assert.Equal(11, loop.Requests.Count());
    }
}
