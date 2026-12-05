using Hearth.Application;
using Hearth.Domain;
using Hearth.Infrastructure.News;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Hearth.Infrastructure.Simulated;

/// <summary>
/// Made-up headlines from an invented paper, so the news card and screen have something to show
/// with no feeds set or the network switched off. Plainly not real news: the source says "Demo news".
/// </summary>
public sealed class SimulatedNews(StateStore store, IntegrationRegistry integrations, TimeProvider time, IOptions<NewsOptions> options) : IHostedService
{
    public const string Source = "Demo news";

    private static readonly (string Title, string Summary, int MinutesAgo)[] Stories =
    [
        ("Library extends weekend hours through the winter", "The main branch will now open at nine on Saturdays and Sundays, with a new reading corner for children.", 18),
        ("Riverside trail reopens after bridge repairs", "Walkers and cyclists can use the full loop again, two weeks ahead of schedule.", 47),
        ("Farmers market moves indoors for the cold months", "Stalls will set up in the old train depot every Saturday morning until March.", 95),
        ("Clear skies expected for this week's meteor shower", "Astronomers suggest looking north-east after midnight, away from street lights.", 140),
        ("Community orchestra announces a free holiday concert", "The program includes carols, a brass quintet and a sing-along for families.", 210),
        ("New bike lanes planned for the downtown loop", "The city will collect comments on the design at two open evenings next month.", 300),
        ("Local bakery wins regional bread award", "Its sourdough rye took first place out of more than eighty entries.", 420),
        ("School science fair draws record entries", "Projects ranged from backyard weather stations to a robot that waters plants.", 600),
    ];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var items = Stories
            .Select((story, index) => new NewsItem($"demo-{index + 1}", story.Title, Source, story.Summary, now.AddMinutes(-story.MinutesAgo), null))
            .ToList();
        store.Update(state => state with { News = new NewsState(NewsState.Latest(items), now) });

        var why = string.Equals(options.Value.Provider, "simulated", StringComparison.OrdinalIgnoreCase)
            ? "News switched off"
            : "No news feeds set";
        integrations.Report(Integrations.News, IntegrationStatus.Simulated, why);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
