using Hearth.Application;

namespace Hearth.Api;

/// <summary>Once a minute, clears timers that have shown "Done" long enough (<see cref="TimerService.ShowDoneFor"/>).</summary>
public sealed partial class TimerSweeper(TimerService timers, TimeProvider time, ILogger<TimerSweeper> logger) : BackgroundService
{
    internal static TimeSpan Every { get; } = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var tick = new PeriodicTimer(Every, time);
        try
        {
            while (await tick.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    timers.RemoveFinished();
                }
                catch (Exception ex) when (ex.IsRecoverable(stoppingToken))
                {
                    LogSweepFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not clear finished timers")]
    private static partial void LogSweepFailed(ILogger logger, Exception exception);
}
