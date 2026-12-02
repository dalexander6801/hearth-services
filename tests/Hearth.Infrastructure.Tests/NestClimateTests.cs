using System.Net;
using System.Text;
using Hearth.Application;
using Hearth.Infrastructure.Nest;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Tests;

/// <summary>The Nest loop against a Google that always fails, on a fake clock.</summary>
public class NestClimateTests
{
    private static readonly IOptions<NestOptions> Settings = Options.Create(new NestOptions
    {
        ProjectId = "project",
        ClientId = "client",
        ClientSecret = "secret",
        RefreshToken = "refresh",
    });

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)] // Google unreachable
    [InlineData(HttpStatusCode.BadRequest)] // the sign-in was revoked
    public async Task A_press_while_google_fails_is_tried_once_a_minute_not_in_a_storm(HttpStatusCode failure)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var time = new FakeTime();
        using var google = new FailingGoogle(failure);
        var store = new StateStore();
        using var tokens = new NestTokens(google, Settings, time);
        using var nest = new NestClimate(store, new IntegrationRegistry(store), tokens, Settings, google, time, NullLogger<NestClimate>.Instance);

        await nest.StartAsync(cancellationToken);
        await WaitUntil(() => google.Requests >= 1, cancellationToken);
        await nest.SetTargetAsync(72, cancellationToken);
        for (var second = 0; second < 60; second++)
        {
            time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(10, cancellationToken);
        }

        await nest.StopAsync(cancellationToken);

        // The first read, and one attempt at the press.
        google.Requests.ShouldBeInRange(2, 3);
        store.Current.Climate.TargetF.ShouldBe(72);
    }

    private static async Task WaitUntil(Func<bool> condition, CancellationToken cancellationToken)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(10, cancellationToken);
        }

        condition().ShouldBeTrue();
    }

    /// <summary>Answers every request, the token refresh included, with <paramref name="status"/>.</summary>
    private sealed class FailingGoogle(HttpStatusCode status) : HttpMessageHandler, IHttpClientFactory
    {
        private int _requests;

        public int Requests => Volatile.Read(ref _requests);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requests);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>A clock that moves only when told to, firing the timers that come due.</summary>
    private sealed class FakeTime : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<FakeTimer> due;
            lock (_gate)
            {
                _now += by;
                due = [.. _timers.Where(t => t.DueAt <= _now)];
                _timers.RemoveAll(due.Contains);
            }

            foreach (var timer in due)
            {
                timer.Fire();
            }
        }

        // One-shot only: Task.Delay and CancellationTokenSource don't use a period.
        private sealed class FakeTimer(FakeTime owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset DueAt { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    owner._timers.Remove(this);
                    if (dueTime != Timeout.InfiniteTimeSpan)
                    {
                        DueAt = owner._now + dueTime;
                        owner._timers.Add(this);
                    }
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner._gate)
                {
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
