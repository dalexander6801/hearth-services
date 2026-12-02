using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.Hue;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

// HueLighting against a fake bridge that serves the captured fixtures in Fixtures/Hue. No network.
public sealed class HueLightingTests : IDisposable
{
    private const string FrontRoom = "00000000-0000-4000-8000-000000000005";
    private const string FrontRoomGroup = "00000000-0000-4000-8000-000000000008";
    private const string FrontRoomRelax = "00000000-0000-4000-8000-000000000041";
    private const string BedroomGroup = "00000000-0000-4000-8000-000000000004";
    private const string LivingRoomGroup = "00000000-0000-4000-8000-000000000013";
    private const string HomeGroup = "00000000-0000-4000-8000-000000000021";
    private const string FrontRoomLamp = "00000000-0000-4000-8000-000000000016";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly StateStore _store = new();
    private readonly FakeBridge _bridge = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _bridge.Dispose();

    // --- Certificate pinning ---

    private static X509Certificate2 SelfSigned(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>The fingerprint as hue-pair.ps1 writes it: lower-case hex pairs separated by colons.</summary>
    private static string Fingerprint(X509Certificate2 certificate) =>
        string.Join(':', Convert.ToHexString(SHA256.HashData(certificate.RawData)).Chunk(2).Select(pair => new string(pair))).ToLowerInvariant();

    private static bool Validate(string? pin, X509Certificate? certificate, SslPolicyErrors errors)
    {
        using var handler = HueLighting.CreateHandler(new HueOptions { CertificateSha256 = pin });
        return handler.SslOptions.RemoteCertificateValidationCallback!(handler, certificate, null, errors);
    }

    [Theory]
    [InlineData(SslPolicyErrors.None)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch)]
    public void A_pinned_bridge_certificate_is_accepted(SslPolicyErrors errors)
    {
        using var bridge = SelfSigned("bridge");

        Validate(Fingerprint(bridge), bridge, errors).ShouldBeTrue();
    }

    [Theory]
    [InlineData(SslPolicyErrors.None)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors)]
    public void Any_other_certificate_is_refused_when_a_pin_is_set_even_one_that_validates(SslPolicyErrors errors)
    {
        using var bridge = SelfSigned("bridge");
        using var impostor = SelfSigned("bridge");

        Validate(Fingerprint(bridge), impostor, errors).ShouldBeFalse();
    }

    [Theory]
    [InlineData(SslPolicyErrors.None)]
    [InlineData(SslPolicyErrors.RemoteCertificateChainErrors)]
    public void Without_a_pin_the_bridge_is_still_reached(SslPolicyErrors errors)
    {
        using var bridge = SelfSigned("bridge");

        Validate(null, bridge, errors).ShouldBeTrue();
        Validate(" ", bridge, errors).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("00:11")]
    public void No_certificate_is_refused(string? pin)
    {
        Validate(pin, null, SslPolicyErrors.None).ShouldBeFalse();
        Validate(pin, null, SslPolicyErrors.RemoteCertificateNotAvailable).ShouldBeFalse();
    }

    // --- Health ---

    [Fact]
    public async Task An_unpinned_bridge_connects_but_shows_as_degraded()
    {
        using var lighting = Create(pin: null);

        var hue = await RunUntilConnected(lighting);

        hue.Status.ShouldBe(IntegrationStatus.Degraded);
        hue.Detail.ShouldBe("Bridge certificate not pinned: run deploy/hue-pair.ps1");
        _store.Current.Lights.Rooms.Count.ShouldBe(3);
    }

    [Fact]
    public async Task A_pinned_bridge_shows_as_ok()
    {
        using var lighting = Create(pin: "00:11:22");

        var hue = await RunUntilConnected(lighting);

        hue.Status.ShouldBe(IntegrationStatus.Ok);
        hue.Detail.ShouldBeNull();
    }

    [Fact]
    public async Task An_unexpected_failure_is_retried_instead_of_stopping_the_integration()
    {
        var failures = 0;
        var serve = _bridge.Respond;
        _bridge.Respond = (request, ct) => Interlocked.Increment(ref failures) == 1
            ? throw new NotSupportedException("Something nobody expected")
            : serve(request, ct);
        using var lighting = Create(pin: "00:11:22");

        var hue = await RunUntilConnected(lighting);

        hue.Status.ShouldBe(IntegrationStatus.Ok);
        failures.ShouldBeGreaterThan(1);
    }

    // --- Event stream ---

    [Fact]
    public async Task A_silent_event_stream_is_given_up_after_the_idle_timeout()
    {
        _bridge.EventStream = () => new BridgeStream(": hi\n\n");
        using var lighting = Create(pin: null);
        lighting.StreamIdleTimeout = TimeSpan.FromMilliseconds(200);

        await lighting.ListenAsync(Ct).WaitAsync(Patience, Ct);
    }

    [Fact]
    public async Task Every_line_restarts_the_idle_timeout()
    {
        // Heartbeats for well past the idle timeout, then a change, then silence.
        var lines = Enumerable.Repeat(": hi\n\n", 8).Append(
            $$$"""data: [{"type":"update","data":[{"id":"{{{FrontRoomLamp}}}","type":"light","dimming":{"brightness":42}}]}]""" + "\n\n");
        _bridge.EventStream = () => new BridgeStream(lines, TimeSpan.FromMilliseconds(150));
        using var lighting = Create(pin: null);
        lighting.StreamIdleTimeout = TimeSpan.FromMilliseconds(600);
        await lighting.LoadAsync(Ct);

        await lighting.ListenAsync(Ct).WaitAsync(Patience, Ct);

        _store.Current.Lights.Rooms.SelectMany(r => r.Lights).Single(l => l.Id == FrontRoomLamp).Brightness.ShouldBe(42);
    }

    [Fact]
    public async Task A_bridge_that_never_answers_the_event_stream_request_times_out()
    {
        _bridge.EventStreamHeaders = Timeout.InfiniteTimeSpan;
        using var lighting = Create(pin: null);
        lighting.StreamConnectTimeout = TimeSpan.FromMilliseconds(200);

        // Without a deadline of its own the request would wait for this guard, and fail as cancelled instead.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(Patience);
        await Should.ThrowAsync<TimeoutException>(lighting.ListenAsync(guard.Token));
    }

    [Fact]
    public async Task Events_about_other_resources_do_not_republish_the_lights()
    {
        var lines = new[]
        {
            """data: [{"type":"update","data":[{"id":"sensor","type":"motion","motion":{"motion":true}}]}]""" + "\n\n",
            """data: [{"type":"update","data":[{"id":"sensor","type":"light_level","light":{"light_level":1000}}]}]""" + "\n\n",
        };
        _bridge.EventStream = () => new BridgeStream(lines, TimeSpan.Zero, hangAtEnd: false);
        using var lighting = Create(pin: null);
        await lighting.LoadAsync(Ct);
        var published = 0;
        _store.Changed += (_, e) => published += e.Name == Slices.Lights ? 1 : 0;

        await lighting.ListenAsync(Ct).WaitAsync(Patience, Ct);

        published.ShouldBe(0);
    }

    // --- Commands ---

    [Fact]
    public async Task Switching_a_room_off_sends_only_off_even_with_a_brightness_and_scene()
    {
        using var lighting = Create(pin: null);
        await lighting.LoadAsync(Ct);
        _bridge.Requests.Clear();

        (await lighting.SetRoomAsync(FrontRoom, new RoomCommand(On: false, Brightness: 50, SceneId: FrontRoomRelax), Ct)).ShouldBeTrue();

        _bridge.Requests.ShouldBe([$$$"""PUT clip/v2/resource/grouped_light/{{{FrontRoomGroup}}} {"on":{"on":false}}"""]);
    }

    [Fact]
    public async Task A_scene_is_recalled_through_the_scene()
    {
        using var lighting = Create(pin: null);
        await lighting.LoadAsync(Ct);
        _bridge.Requests.Clear();

        (await lighting.SetRoomAsync(FrontRoom, new RoomCommand(On: true, SceneId: FrontRoomRelax), Ct)).ShouldBeTrue();

        _bridge.Requests.ShouldBe([$$$"""PUT clip/v2/resource/scene/{{{FrontRoomRelax}}} {"recall":{"action":"active"}}"""]);
    }

    [Fact]
    public async Task All_lights_is_one_request_to_the_whole_home()
    {
        using var lighting = Create(pin: null);
        await lighting.LoadAsync(Ct);
        _bridge.Requests.Clear();

        await lighting.SetAllAsync(false, Ct);

        _bridge.Requests.ShouldBe([$$$"""PUT clip/v2/resource/grouped_light/{{{HomeGroup}}} {"on":{"on":false}}"""]);
    }

    [Fact]
    public async Task Without_a_whole_home_group_every_room_is_tried_even_after_a_failure()
    {
        _bridge.WithoutHome = true;
        _bridge.FailingPut = $"clip/v2/resource/grouped_light/{BedroomGroup}";
        using var lighting = Create(pin: null);
        await lighting.LoadAsync(Ct);
        _bridge.Requests.Clear();

        await Should.ThrowAsync<HttpRequestException>(lighting.SetAllAsync(true, Ct));

        _bridge.Requests.Order().ShouldBe(new[] { BedroomGroup, FrontRoomGroup, LivingRoomGroup }
            .Select(group => $$$"""PUT clip/v2/resource/grouped_light/{{{group}}} {"on":{"on":true}}""")
            .Order());
    }

    // --- Plumbing ---

    private HueLighting Create(string? pin) => new(
        _store,
        new IntegrationRegistry(_store),
        _bridge,
        Options.Create(new HueOptions { BridgeAddress = "bridge.test", AppKey = "test-key", CertificateSha256 = pin }),
        TimeProvider.System,
        NullLogger<HueLighting>.Instance)
    {
        ReconnectDelay = TimeSpan.FromMilliseconds(50),
    };

    /// <summary>Runs the background loop until the integration reports something other than offline.</summary>
    private async Task<Integration> RunUntilConnected(HueLighting lighting)
    {
        await lighting.StartAsync(Ct);
        try
        {
            var deadline = DateTime.UtcNow + Patience;
            while (DateTime.UtcNow < deadline)
            {
                if (_store.Current.System.Integrations.SingleOrDefault(i => i.Id == "hue") is { Status: not IntegrationStatus.Offline } hue)
                {
                    return hue;
                }

                await Task.Delay(20, Ct);
            }

            throw new TimeoutException("The integration never connected.");
        }
        finally
        {
            await lighting.StopAsync(Ct);
        }
    }

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Hue", name));

    /// <summary>Serves the captured resources, accepts commands, and holds the event stream open.</summary>
    private sealed class FakeBridge : HttpMessageHandler, IHttpClientFactory
    {
        public FakeBridge() => Respond = Serve;

        public List<string> Requests { get; } = [];

        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }

        public Func<Stream> EventStream { get; set; } = () => new BridgeStream(": hi\n\n");

        public TimeSpan EventStreamHeaders { get; set; } = TimeSpan.Zero;

        public bool WithoutHome { get; set; }

        public string? FailingPut { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://bridge.test/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                lock (Requests)
                {
                    Requests.Add($"PUT {request.RequestUri!.AbsolutePath.TrimStart('/')} {body}");
                }
            }

            return await Respond(request, cancellationToken);
        }

        private async Task<HttpResponseMessage> Serve(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            if (path == "eventstream/clip/v2")
            {
                await Task.Delay(EventStreamHeaders, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(EventStream()) };
            }

            if (request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(path == FailingPut ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[],"errors":[]}"""),
                };
            }

            var type = path["clip/v2/resource/".Length..];
            var json = JsonNode.Parse(Fixture($"{type}.json"))!;
            if (WithoutHome && type == "grouped_light")
            {
                var data = (JsonArray)json["data"]!;
                foreach (var home in data.Where(g => g!["owner"]!["rtype"]!.GetValue<string>() == "bridge_home").ToList())
                {
                    data.Remove(home);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>An event stream: the given chunks, one per interval, then (by default) silence until cancelled.</summary>
    private sealed class BridgeStream(IEnumerable<string> chunks, TimeSpan interval, bool hangAtEnd = true) : Stream
    {
        private readonly IEnumerator<string> _chunks = chunks.GetEnumerator();
        private byte[] _pending = [];
        private bool _started;

        public BridgeStream(string opening)
            : this([opening], TimeSpan.Zero)
        {
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pending.Length == 0)
            {
                if (_started)
                {
                    await Task.Delay(interval, cancellationToken);
                }

                _started = true;
                if (!_chunks.MoveNext())
                {
                    if (!hangAtEnd)
                    {
                        return 0;
                    }

                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                _pending = Encoding.UTF8.GetBytes(_chunks.Current);
            }

            var count = Math.Min(buffer.Length, _pending.Length);
            _pending.AsSpan(0, count).CopyTo(buffer.Span);
            _pending = _pending[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _chunks.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
