using System.Net;
using System.Text;

namespace Hearth.Api.Tests;

// The API runs with real keys on the developer's PC, where any web page in the browser can send it
// requests. Only the panel's own pages may change anything.
public sealed class HttpSafetyTests(HearthApp app) : IClassFixture<HearthApp>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Action<HttpRequestMessage>? configure = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        configure?.Invoke(request);
        return app.CreateClient().SendAsync(request, Ct);
    }

    private static Action<HttpRequestMessage> From(string origin) => request => request.Headers.Add("Origin", origin);

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:3000")]
    [InlineData("null")]
    public async Task A_command_from_another_site_is_refused(string origin)
    {
        (await SendAsync(HttpMethod.Post, "/api/media/next", From(origin))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, "/api/routines/all-off/run", From(origin))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Delete, "/api/timers/nope", From(origin))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("http://localhost")] // the page and the API on one origin
    [InlineData("http://localhost:5177")] // the Vite dev server, which proxies to the API
    [InlineData("http://localhost:8080")] // the kiosk, through nginx, which drops the port from Host
    public async Task A_command_from_the_panel_is_accepted(string origin) =>
        (await SendAsync(HttpMethod.Post, "/api/media/next", From(origin))).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    [Fact]
    public async Task A_command_without_an_origin_is_accepted() =>
        (await SendAsync(HttpMethod.Post, "/api/media/next")).StatusCode.ShouldBe(HttpStatusCode.NoContent);

    [Fact]
    public async Task Reading_state_needs_no_origin_check_but_a_cross_site_fetch_is_refused()
    {
        (await SendAsync(HttpMethod.Get, "/api/state", From("https://evil.example"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Get, "/api/map/tiles/base/1/0/0.png", r => r.Headers.Add("Sec-Fetch-Site", "cross-site")))
            .StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, "/api/state", r => r.Headers.Add("Sec-Fetch-Site", "same-origin"))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_hub_refuses_pages_from_another_site()
    {
        (await SendAsync(HttpMethod.Post, "/hub/home/negotiate?negotiateVersion=1", From("https://evil.example"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Get, "/hub/home?id=abc", From("https://evil.example"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(HttpMethod.Post, "/hub/home/negotiate?negotiateVersion=1", From("http://localhost:5177"))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, "/hub/home/negotiate?negotiateVersion=1")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // DNS rebinding: a page whose own host name now points at this machine.
    [Fact]
    public async Task A_request_for_another_host_name_is_refused()
    {
        (await SendAsync(HttpMethod.Get, "/api/state", r => r.Headers.Host = "evil.example")).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await SendAsync(HttpMethod.Get, "/api/state", r => r.Headers.Host = "127.0.0.1:5210")).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_oversized_body_is_refused()
    {
        var label = new string('x', 20_000);
        using var body = new StringContent($$"""{"label":"{{label}}","durationSec":60}""", Encoding.UTF8, "application/json");

        (await SendAsync(HttpMethod.Post, "/api/timers", content: body)).StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task Map_tiles_are_rationed()
    {
        // Its own app, so the other tests' tiles don't count.
        await using var fresh = new HearthApp();
        var client = fresh.CreateClient();

        var served = 0;
        while (served < 1000)
        {
            var response = await client.GetAsync($"/api/map/tiles/base/12/{1000 + served}/1586.png", Ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                break;
            }

            served++;
        }

        // Enough for the Traffic screen to draw both layers several times over, and no more.
        served.ShouldBeGreaterThanOrEqualTo(200);
        served.ShouldBeLessThan(400);
    }
}
