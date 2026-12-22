using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Model;
using Jellyfin.Plugin.DvbI.Streaming;
using Jellyfin.Plugin.DvbI.Tvheadend;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.DvbI.Tests;

public sealed class TvhClientTests : IDisposable
{
    private static readonly IServerApplicationHost AppHost = StubProxy.Create<IServerApplicationHost>(
        (method, _) => method.Name == nameof(IServerApplicationHost.GetApiUrlForLocalAccess) ? "http://127.0.0.1:8096" : null);

    private readonly string _file = Path.Combine(Path.GetTempPath(), "dvbi-test-" + Guid.NewGuid().ToString("N"), "services.json");
    private int _tickets;
    private bool _down;

    public void Dispose()
    {
        if (Directory.Exists(Path.GetDirectoryName(_file)))
        {
            Directory.Delete(Path.GetDirectoryName(_file)!, true);
        }
    }

    private static TvhSettings Settings(string host = "tvheadend.local") => TvhSettings.Create(host + ":9981", "user", "very-secret", "pass")!;

    private TvhClient Client() => new(NullLogger<TvhClient>.Instance, () => _file, () => new StubHttp(Respond));

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        if (_down)
        {
            throw new HttpRequestException("down");
        }

        return request.RequestUri!.AbsolutePath switch
        {
            "/api/mpegts/mux/grid" => StubHttp.Text("""{"entries":[{"uuid":"m1","onid":8468,"tsid":65536,"delsys":"DVB-T2"}]}"""),
            "/api/mpegts/service/grid" => StubHttp.Text("""{"entries":[{"uuid":"s1","svcname":"One","sid":17,"enabled":true,"encrypted":false,"multiplex_uuid":"m1","channel":["c1"]}]}"""),
            "/playlist/ticket/channel/c1" => StubHttp.Text("#EXTM3U\nhttp://tvheadend.local:9981/stream/channelid/1?ticket=T" + (++_tickets) + "&profile=x\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    [Fact]
    public async Task ReadsServices()
    {
        using var client = Client();
        var service = Assert.Single(await client.GetServicesAsync(Settings(), true, CancellationToken.None));
        Assert.Equal(("s1", "One", 17, 8468, null, DeliveryKind.DvbT, "c1", "DVB-T2"), (service.Uuid, service.Name, service.ServiceId, service.OriginalNetworkId, service.TransportStreamId, service.Delivery, service.ChannelUuid, service.DeliverySystem));
    }

    [Fact]
    public async Task KeepsLastKnownServicesAcrossRestarts()
    {
        using (var client = Client())
        {
            Assert.True((await client.GetServicesOrLastKnownAsync(Settings(), true, CancellationToken.None)).IsCurrent);
        }

        _down = true;
        using var restarted = Client();
        var (services, isCurrent) = await restarted.GetServicesOrLastKnownAsync(Settings(), true, CancellationToken.None);
        Assert.False(isCurrent);
        Assert.Equal("DVB-T2", Assert.Single(services!).DeliverySystem);
        Assert.DoesNotContain("very-secret", await File.ReadAllTextAsync(_file), StringComparison.Ordinal);

        Assert.Null((await restarted.GetServicesOrLastKnownAsync(Settings("other.local"), true, CancellationToken.None)).Services);

        _down = false;
        Assert.True((await restarted.GetServicesOrLastKnownAsync(Settings(), false, CancellationToken.None)).IsCurrent);
    }

    [Fact]
    public async Task OpenStreamsGetANewTicketForEveryRequest()
    {
        using var client = Client();
        var redirector = new TvhStreamRedirector(client, AppHost);
        var (url, release) = redirector.Register(Settings(), "c1");
        Assert.StartsWith("http://127.0.0.1:8096/DvbI/Broadcast/", url.AbsoluteUri, StringComparison.Ordinal);

        var token = url.Segments.Last();
        Assert.Contains("ticket=T1&profile=pass", (await redirector.GetStreamUrlAsync(token, CancellationToken.None))!.Query, StringComparison.Ordinal);
        Assert.Contains("ticket=T2&profile=pass", (await redirector.GetStreamUrlAsync(token, CancellationToken.None))!.Query, StringComparison.Ordinal);
        Assert.Null(await redirector.GetStreamUrlAsync("unknown", CancellationToken.None));

        release();
        Assert.Null(await redirector.GetStreamUrlAsync(token, CancellationToken.None));
    }

    [Fact]
    public async Task DashProxyKeepsEncodedUrlsAndEndsWithTheStream()
    {
        const string Upstream = "https://cdn.example.org/a%20b/%C3%A4/live.mpd";
        var http = new StubHttp(_ => StubHttp.Text("""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static"><Period/></MPD>"""));
        IStreamPreparer proxy = new DashManifestProxy(http, AppHost, NullLogger<DashManifestProxy>.Instance);
        var prepared = proxy.Prepare(DeliveryKind.Dash, new Uri(Upstream), "agent");
        var token = prepared.InputUrl.Segments[^2].TrimEnd('/');

        var manifest = await ((DashManifestProxy)proxy).GetManifestAsync(token, CancellationToken.None);
        Assert.Contains("<BaseURL>https://cdn.example.org/a%20b/%C3%A4/</BaseURL>", manifest!, StringComparison.Ordinal);
        Assert.Equal(Upstream, http.Requests[0].RequestUri!.AbsoluteUri);

        prepared.Release();
        Assert.Null(await ((DashManifestProxy)proxy).GetManifestAsync(token, CancellationToken.None));
    }
}
