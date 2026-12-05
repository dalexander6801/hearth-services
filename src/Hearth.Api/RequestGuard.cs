using Hearth.Application;
using Microsoft.Extensions.Primitives;

namespace Hearth.Api;

/// <summary>
/// Keeps other web pages away from the API. A browser lets any page send a form POST or open a
/// WebSocket to localhost, so a command or a hub connection is refused when the browser says it comes
/// from a page that isn't the panel. Requests without an Origin header (curl, tests, servers) are not
/// from a web page and pass. Host names are checked separately, by AllowedHosts.
/// </summary>
public static partial class RequestGuard
{
    /// <summary>Configuration key: origins besides the API's own that may send commands, such as the Vite dev server.</summary>
    public const string AllowedOriginsKey = "AllowedOrigins";

    /// <summary>Every request body is a small JSON command; this leaves plenty of room.</summary>
    public const long MaxBodyBytes = 16 * 1024;

    /// <summary>Where each phone posts its Apple Health by the day (<see cref="IHealthFeed"/>).</summary>
    public const string HealthFeedPath = "/api/health/feed";

    /// <summary>A post of every metric for a month is a few hundred kilobytes; the week's metrics alone, a few.</summary>
    public const long HealthFeedMaxBytes = 2 * 1024 * 1024;

    public static IApplicationBuilder UseRequestGuard(this WebApplication app)
    {
        var allowed = app.Configuration.GetSection(AllowedOriginsKey).Get<string[]>() ?? [];
        var origins = new HashSet<string>(allowed.Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RequestGuard));

        return app.Use(async (context, next) =>
        {
            var request = context.Request;

            // A cross-site fetch can't read the answer, but it can still spend the TomTom tile quota.
            if (request.Headers["Sec-Fetch-Site"] == "cross-site" || (NeedsOriginCheck(request) && !IsAllowed(request, origins)))
            {
                LogRefused(logger, request.Method, request.Path);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            // Kestrel enforces its own limit while the body streams in; this answers early, and in tests.
            if (request.ContentLength > (request.Path.Equals(HealthFeedPath, StringComparison.OrdinalIgnoreCase) ? HealthFeedMaxBytes : MaxBodyBytes))
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            await next(context);
        });
    }

    private static bool NeedsOriginCheck(HttpRequest request) =>
        !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || request.Path.StartsWithSegments("/hub");

    private static bool IsAllowed(HttpRequest request, HashSet<string> origins)
    {
        var origin = request.Headers.Origin;
        if (StringValues.IsNullOrEmpty(origin))
        {
            return true;
        }

        var value = origin.ToString();
        return origins.Contains(value) || string.Equals(value, $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused {Method} {Path} from another site")]
    private static partial void LogRefused(ILogger logger, string method, PathString path);
}
