namespace UpsMonitor.Core;

public interface IUpsProvider : IAsyncDisposable
{
    UpsDeviceInfo? Device { get; }

    Task<bool> ConnectAsync(CancellationToken cancellationToken);

    Task<UpsSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken);

    void Disconnect();
}

public interface IUpsEventSink
{
    Task WriteAsync(UpsEvent upsEvent, CancellationToken cancellationToken);
}

public interface IUpsSnapshotSink
{
    Task WriteAsync(UpsSnapshot snapshot, CancellationToken cancellationToken);
}

public sealed record UpsEventSinkFailure(Type SinkType, Exception Error);

public sealed class UpsEventSinkWriteException : AggregateException
{
    internal UpsEventSinkWriteException(List<UpsEventSinkFailure> failures)
        : base(
            $"Failed to save a UPS event to {string.Join(", ", failures.Select(failure => failure.SinkType.Name))}.",
            failures.Select(failure => failure.Error))
    {
        Failures = failures.AsReadOnly();
    }

    public IReadOnlyList<UpsEventSinkFailure> Failures { get; }
}

public sealed class CompositeUpsEventSink(params IUpsEventSink[] sinks) : IUpsEventSink
{
    public async Task WriteAsync(UpsEvent upsEvent, CancellationToken cancellationToken)
    {
        List<UpsEventSinkFailure>? failures = null;
        foreach (var sink in sinks)
        {
            try
            {
                await sink.WriteAsync(upsEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                (failures ??= []).Add(new UpsEventSinkFailure(sink.GetType(), exception));
            }
        }

        if (failures is not null)
        {
            throw new UpsEventSinkWriteException(failures);
        }
    }
}

public sealed class UpsMonitorEngine : IAsyncDisposable
{
    private readonly IUpsProvider _provider;
    private readonly IUpsEventSink _eventSink;
    private readonly IUpsSnapshotSink? _snapshotSink;
    private readonly UpsEventDetector _eventDetector;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _lifecycleLock = new();
    private CancellationTokenSource? _runCancellation;
    private Task? _runTask;
    private volatile bool _rescanRequested;
    private int _pollIntervalMs;

    public UpsMonitorEngine(
        IUpsProvider provider,
        IUpsEventSink eventSink,
        int pollIntervalMs,
        TimeSpan runtimeLowThreshold,
        IUpsSnapshotSink? snapshotSink = null,
        UpsAlertThresholds? alertThresholds = null)
    {
        _provider = provider;
        _eventSink = eventSink;
        _snapshotSink = snapshotSink;
        _pollIntervalMs = ValidatePollInterval(pollIntervalMs);
        _eventDetector = new UpsEventDetector(runtimeLowThreshold, alertThresholds);
    }

    public event Action<UpsSnapshot>? SnapshotUpdated;

    public event Action<UpsEvent>? EventDetected;

    public event Action<Exception>? MonitorError;

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_runTask is not null)
            {
                return;
            }

            _runCancellation = new CancellationTokenSource();
            _runTask = Task.Run(() => RunAsync(_runCancellation.Token));
        }
    }

    public void SetPollInterval(int milliseconds)
    {
        _pollIntervalMs = ValidatePollInterval(milliseconds);
        Wake();
    }

    public void SetRuntimeLowThreshold(TimeSpan threshold)
    {
        _eventDetector.SetRuntimeLowThreshold(threshold);
    }

    public void SetAlertThresholds(UpsAlertThresholds thresholds)
    {
        _eventDetector.SetAlertThresholds(thresholds);
    }

    public void NotifyDeviceChange()
    {
        _rescanRequested = true;
        Wake();
    }

    public async Task StopAsync()
    {
        Task? runTask;
        lock (_lifecycleLock)
        {
            runTask = _runTask;
            _runCancellation?.Cancel();
        }

        Wake();
        if (runTask is not null)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        lock (_lifecycleLock)
        {
            _runTask = null;
            _runCancellation?.Dispose();
            _runCancellation = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _provider.Disconnect();
        await _provider.DisposeAsync().ConfigureAwait(false);
        _wakeSignal.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_rescanRequested)
                {
                    _rescanRequested = false;
                    _provider.Disconnect();
                }

                if (_provider.Device is null && !await _provider.ConnectAsync(cancellationToken).ConfigureAwait(false))
                {
                    await PublishAsync(UpsSnapshot.Disconnected(DateTimeOffset.Now), cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var snapshot = await _provider.ReadSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    await PublishAsync(snapshot, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _provider.Disconnect();
                MonitorError?.Invoke(exception);
                await PublishAsync(UpsSnapshot.Disconnected(DateTimeOffset.Now), cancellationToken).ConfigureAwait(false);
            }

            await WaitForNextPollAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PublishAsync(UpsSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (_snapshotSink is not null)
        {
            try
            {
                await _snapshotSink.WriteAsync(snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                MonitorError?.Invoke(exception);
            }
        }

        SnapshotUpdated?.Invoke(snapshot);
        var events = _eventDetector.Observe(snapshot);
        if (events.Count == 0)
        {
            return;
        }

        for (var i = 0; i < events.Count; i++)
        {
            var upsEvent = events[i];
            EventDetected?.Invoke(upsEvent);
            try
            {
                await _eventSink.WriteAsync(upsEvent, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                MonitorError?.Invoke(exception);
            }
        }
    }

    private async Task WaitForNextPollAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _wakeSignal.WaitAsync(_pollIntervalMs, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Wake()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            _wakeSignal.Release();
        }
    }

    private static int ValidatePollInterval(int milliseconds) =>
        milliseconds is >= 250 and <= 60_000
            ? milliseconds
            : throw new ArgumentOutOfRangeException(nameof(milliseconds), "Poll interval must be between 250 and 60000 ms.");
}
