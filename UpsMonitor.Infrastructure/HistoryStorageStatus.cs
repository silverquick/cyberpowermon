namespace UpsMonitor.Infrastructure;

public enum HistoryStorageAvailability { Starting, Available, Retrying, Stopped }

public enum HistoryStorageFailure
{
    None, Contention, Access, Capacity, InputOutput, Corrupt, UnsupportedSchema, Unexpected, Shutdown,
}

public readonly record struct HistoryLossCounts(long Snapshots, long HealthObservations, long Events)
{
    public long Total => Snapshots + HealthObservations + Events;
}

public sealed record HistoryStorageStatus(
    HistoryStorageAvailability Availability, HistoryStorageFailure Failure, string? Detail, HistoryLossCounts Losses,
    bool RollupWritePending = false);

public enum HistoryFlushResult { Completed, TimedOut, Stopped, Unavailable, TooManyWaiters, Canceled }

public enum HistoryReadAvailability { Available, Unavailable, Stopped }

public sealed class HistoryReadUnavailableException(HistoryReadAvailability availability)
    : InvalidOperationException($"History read is {availability}.")
{
    public HistoryReadAvailability Availability { get; } = availability;
}

public sealed class HistoryEventRejectedException(bool storeStopped)
    : InvalidOperationException(storeStopped ? "The history store is stopped." : "The history write queue is full.")
{
    public bool StoreStopped { get; } = storeStopped;
}

public sealed record HistoryShutdownResult(
    bool WriterStopped, HistoryLossCounts Unprocessed, bool WriteInProgress, int PendingRollups);

internal sealed record HistoryQueueLimits(int Total, int Snapshots, int HealthObservations)
{
    internal static HistoryQueueLimits Default { get; } = new(4096, 3776, 64);
}
