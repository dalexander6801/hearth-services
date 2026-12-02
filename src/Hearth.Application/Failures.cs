namespace Hearth.Application;

public static class Failures
{
    /// <summary>
    /// True for a failure that a loop or a routine should log and carry on from: anything except the
    /// cancellation of <paramref name="cancellationToken"/> itself (the caller stopping). An HTTP
    /// timeout arrives as a <see cref="TaskCanceledException"/> while the caller is still running, so
    /// it counts as recoverable.
    /// </summary>
    /// <example><c>catch (Exception ex) when (ex.IsRecoverable(stoppingToken))</c></example>
    public static bool IsRecoverable(this Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
}
