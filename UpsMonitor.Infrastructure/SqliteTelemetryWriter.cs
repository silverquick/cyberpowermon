using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using UpsMonitor.Core;

namespace UpsMonitor.Infrastructure;

public sealed partial class SqliteTelemetryStore
{
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(1.5);
    private const int MaximumFlushWaiters = 32;
    private static readonly TimeSpan LossNotificationInterval = TimeSpan.FromSeconds(5);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly TimeProvider _retryClock;
    private readonly HistoryQueueLimits _limits;
    private readonly LinkedList<HistoryWriteRequest> _queue = new();
    private readonly int[] _pendingCounts = new int[3];
    private readonly List<FlushWaiter> _flushWaiters = [];
    private readonly CancellationTokenSource _stopSignal = new();
    private TaskCompletionSource? _wake;
    private TaskCompletionSource<Exception?>? _initialization;
    private Task? _worker;
    private Task<HistoryShutdownResult>? _shutdown;
    private bool _stopRequested;
    private bool _shutdownFenced;
    private long _shutdownStarted;
    private volatile int _pendingRollups;
    private HistoryWriteRequest? _inFlight;
    private long _sequence;
    private string? _observedDeviceId;
    private bool _schemaReady;
    private HistoryStorageStatus _status = new(HistoryStorageAvailability.Starting, HistoryStorageFailure.None, null, default);
    private HistoryStorageStatus? _notification;
    private bool _notificationScheduled;
    private long _lastNotifiedLoss;
    private ITimer? _lossNotificationTimer;

    internal Action? BeforeWriterOpen { get; init; }
    internal Task WriterCompletion
    {
        get { lock (_gate) return _worker ?? Task.CompletedTask; }
    }

    public event Action<HistoryStorageStatus>? StatusChanged;
    public event Action<Exception>? StorageError;

    public HistoryStorageStatus Status
    {
        get { lock (_gate) return _status; }
    }

    public void Start()
    {
        lock (_gate) StartLocked();
    }

    private void StartLocked()
    {
        if (!_stopRequested)
        {
            _worker ??= Task.Run(RunWriterAsync);
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Task<Exception?> attempt;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_stopRequested, this);
            if (_status.Availability == HistoryStorageAvailability.Stopped)
                throw new HistoryReadUnavailableException(HistoryReadAvailability.Stopped);
            if (_schemaReady)
                return;

            attempt = (_initialization ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            StartLocked();
        }

        if (await attempt.WaitAsync(cancellationToken).ConfigureAwait(false) is { } failure)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
    }

    public Task WriteAsync(UpsSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deviceId = snapshot.Device is { } device ? UpsDeviceIdentity.Create(device) : null;
        lock (_gate)
        {
            if (deviceId is not null)
                _observedDeviceId = deviceId;

            if (_observedDeviceId is not null)
                Enqueue(new SnapshotWriteRequest(snapshot, _observedDeviceId));
        }
        return Task.CompletedTask;
    }

    public Task WriteAsync(UpsEvent upsEvent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_stopRequested, this);
            if (_observedDeviceId is null)
                Lose(WriteKind.Event);
            else if (!Enqueue(new EventWriteRequest(upsEvent, _observedDeviceId)))
                throw new HistoryEventRejectedException(_status.Availability == HistoryStorageAvailability.Stopped);
        }
        return Task.CompletedTask;
    }

    public Task RecordBatteryHealthAsync(
        BatteryHealthObservation observation,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) Enqueue(new HealthWriteRequest(observation));
        return Task.CompletedTask;
    }

    // The gate is held by the caller. Counts include the one request owned by the worker.
    private bool Enqueue(HistoryWriteRequest request)
    {
        if (_stopRequested)
            return false;

        var kind = request.Kind;
        var limit = kind switch
        {
            WriteKind.Snapshot => _limits.Snapshots,
            WriteKind.Health => _limits.HealthObservations,
            _ => _limits.Total,
        };

        if (_status.Availability == HistoryStorageAvailability.Stopped ||
            (_pendingCounts[(int)kind] >= limit && !EvictOldest(kind)) ||
            (_queue.Count + (_inFlight is null ? 0 : 1) >= _limits.Total &&
             !EvictOldest(WriteKind.Snapshot) &&
             (kind == WriteKind.Snapshot || !EvictOldest(WriteKind.Health))))
        {
            Lose(kind);
            return false;
        }

        request.Sequence = ++_sequence;
        _queue.AddLast(request);
        _pendingCounts[(int)kind]++;
        WakeWriter();
        return true;
    }

    private bool EvictOldest(WriteKind kind)
    {
        if (kind == WriteKind.Event || _pendingCounts[(int)kind] == 0)
            return false;

        for (var node = _queue.First; node is not null; node = node.Next)
        {
            if (node.Value.Kind != kind)
                continue;

            _queue.Remove(node);
            _pendingCounts[(int)kind]--;
            Lose(kind);
            return true;
        }
        return false;
    }

    public Task<HistoryFlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
        FlushAsync(FlushTimeout, includeRollups: true, cancellationToken);

    internal Task<HistoryFlushResult> FlushDataAsync(CancellationToken cancellationToken) =>
        FlushAsync(FlushTimeout, includeRollups: false, cancellationToken);

    internal async Task<HistoryFlushResult> FlushAsync(
        TimeSpan timeout, bool includeRollups, CancellationToken cancellationToken)
    {
        FlushWaiter waiter;
        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested)
                return HistoryFlushResult.Canceled;
            if (_stopRequested || _status.Availability == HistoryStorageAvailability.Stopped)
                return HistoryFlushResult.Stopped;
            if (!includeRollups && _schemaReady && _inFlight is null && _queue.Count == 0)
                return HistoryFlushResult.Completed;
            if (_status.Availability == HistoryStorageAvailability.Retrying &&
                _status.Failure != HistoryStorageFailure.Contention)
                return HistoryFlushResult.Unavailable;
            if (_flushWaiters.Count >= MaximumFlushWaiters)
                return HistoryFlushResult.TooManyWaiters;

            waiter = new(_sequence, includeRollups);
            _flushWaiters.Add(waiter);
            StartLocked();
            WakeWriter();
        }

        try
        {
            return await waiter.Completion.Task.WaitAsync(timeout, _clock, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return HistoryFlushResult.TimedOut;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HistoryFlushResult.Canceled;
        }
        finally
        {
            lock (_gate) _flushWaiters.Remove(waiter);
        }
    }

    public HistoryReadAvailability ReadAvailability
    {
        get
        {
            lock (_gate)
            {
                if (_stopRequested)
                    return HistoryReadAvailability.Stopped;
                return _schemaReady ? HistoryReadAvailability.Available : HistoryReadAvailability.Unavailable;
            }
        }
    }

    public Task<HistoryReadAvailability> PrepareReadAsync(CancellationToken cancellationToken = default) =>
        PrepareReadAsync(includeRollups: true, cancellationToken);

    private async Task<HistoryReadAvailability> PrepareReadAsync(bool includeRollups, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var availability = ReadAvailability;
        if (availability != HistoryReadAvailability.Available)
            return availability;

        if (Status.Availability == HistoryStorageAvailability.Available)
            await FlushAsync(FlushTimeout, includeRollups, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        return ReadAvailability;
    }

    private async Task<SqliteConnection> OpenReadConnectionAsync(bool includeRollups, CancellationToken cancellationToken)
    {
        var availability = await PrepareReadAsync(includeRollups, cancellationToken).ConfigureAwait(false);
        if (availability != HistoryReadAvailability.Available)
            throw new HistoryReadUnavailableException(availability);

        var connection = new SqliteConnection(_readConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public Task<HistoryShutdownResult> StopAsync()
    {
        lock (_gate)
        {
            if (_shutdown is not null)
                return _shutdown;

            _shutdownStarted = _clock.GetTimestamp();
            Volatile.Write(ref _stopRequested, true);
            _ = _stopSignal.CancelAsync();
            WakeWriter();
            _shutdown = WaitForShutdownAsync(_worker ?? Task.CompletedTask);
            return _shutdown;
        }
    }

    private async Task<HistoryShutdownResult> WaitForShutdownAsync(Task worker)
    {
        try
        {
            await worker.WaitAsync(ShutdownTimeout, _clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The native operation owns the connection until it returns.
            Volatile.Write(ref _shutdownFenced, true);
        }

        lock (_gate)
        {
            var result = new HistoryShutdownResult(worker.IsCompleted, PendingCounts(), _inFlight is not null, _pendingRollups);
            AbandonPendingRequests();
            FinishInitialization(new ObjectDisposedException(nameof(SqliteTelemetryStore)));
            CompleteWaiters(HistoryFlushResult.Stopped);
            SetStoppedOnShutdown();
            _lossNotificationTimer?.Dispose();
            _lossNotificationTimer = null;
            if (_status.Losses.Total != _lastNotifiedLoss)
                ScheduleStatusNotification();
            return result;
        }
    }

    private bool ShutdownExpired => Volatile.Read(ref _shutdownFenced) ||
        Volatile.Read(ref _stopRequested) && _clock.GetElapsedTime(_shutdownStarted) >= ShutdownTimeout;

    private void CheckWriteDeadline()
    {
        if (ShutdownExpired)
            throw new OperationCanceledException("The history writer shutdown budget expired.");
    }

    private async Task RunWriterAsync()
    {
        SqliteConnection? connection = null;
        RetryKind? previousRetry = null;
        var retryDelay = TimeSpan.Zero;
        try
        {
            while (!ShutdownExpired)
            {
                HistoryWriteRequest? request = null;
                FlushWaiter[]? rollupWaiters = null;
                var finalFlush = false;
                try
                {
                    if (connection is null)
                    {
                        lock (_gate)
                        {
                            if (_stopRequested && (previousRetry == RetryKind.Recoverable || _queue.Count == 0 && _inFlight is null))
                                break;
                        }
                        connection = OpenWriter();
                        lock (_gate)
                        {
                            _schemaReady = true;
                            FinishInitialization(null);
                            if (_inFlight is null)
                                SetStatus(HistoryStorageAvailability.Available);
                        }
                        if (_inFlight is null)
                            previousRetry = null;
                    }

                    Task? wait = null;
                    lock (_gate)
                    {
                        if (ShutdownExpired)
                            break;

                        if (_inFlight is null)
                        {
                            rollupWaiters = TakeReadyWaiters();
                            if (rollupWaiters.Length == 0 && _queue.First is { } head)
                            {
                                _inFlight = head.Value;
                                _queue.RemoveFirst();
                            }
                        }

                        request = _inFlight;
                        if (request is null && rollupWaiters?.Length == 0)
                        {
                            if (_stopRequested)
                                finalFlush = true;
                            else
                                wait = (_wake ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                        }
                    }

                    if (wait is not null)
                    {
                        await wait.ConfigureAwait(false);
                        continue;
                    }

                    if (request is not null)
                    {
                        WriteRequest(connection, request);
                        lock (_gate) FinishRequest(request, lost: false);
                        if (request is SnapshotWriteRequest snapshot)
                            MaybeCleanup(connection, snapshot.Snapshot.Timestamp);
                    }
                    else
                    {
                        FlushActiveRollups(connection);
                        lock (_gate) FinishRollupWaiters(rollupWaiters!, HistoryFlushResult.Completed);
                    }

                    lock (_gate) SetStatus(HistoryStorageAvailability.Available);
                    previousRetry = null;
                    if (finalFlush)
                        break;
                }
                catch (Exception error) when (!ShutdownExpired)
                {
                    var writeFailure = error as WriteFailure;
                    var cause = writeFailure?.InnerException ?? error;
                    var (kind, reason) = ClassifyFailure(cause, request is not null || rollupWaiters is { Length: > 0 } || finalFlush);
                    bool report;
                    lock (_gate)
                    {
                        if (request is not null && (writeFailure?.RetrySafe != true || kind is RetryKind.Request or RetryKind.Terminal))
                            FinishRequest(request, lost: true);

                        report = kind == RetryKind.Request || _status.Failure != reason;
                        if (kind == RetryKind.Terminal)
                        {
                            AbandonPendingRequests();
                            SetStatus(HistoryStorageAvailability.Stopped, reason, cause.Message);
                            CompleteWaiters(HistoryFlushResult.Stopped);
                        }
                        else if (kind != RetryKind.Request)
                        {
                            SetStatus(HistoryStorageAvailability.Retrying, reason, cause.Message);
                            if (kind == RetryKind.Recoverable)
                                CompleteWaiters(HistoryFlushResult.Unavailable);
                        }

                        if (rollupWaiters is not null)
                            FinishRollupWaiters(rollupWaiters, HistoryFlushResult.Unavailable);

                        if (connection is null)
                            FinishInitialization(cause);
                    }

                    if (report)
                        NotifySubscribers(StorageError, cause);

                    if (kind == RetryKind.Terminal || finalFlush && kind == RetryKind.Request)
                        break;

                    if (kind == RetryKind.Recoverable || writeFailure is { RetrySafe: false })
                    {
                        connection?.Dispose();
                        connection = null;
                    }

                    if (kind == RetryKind.Request)
                        continue;

                    retryDelay = NextRetryDelay(kind, previousRetry, retryDelay);
                    previousRetry = kind;
                    if (!await WaitForRetryAsync(kind, retryDelay).ConfigureAwait(false))
                        break;
                }
            }
        }
        catch (Exception error)
        {
            if (!ShutdownExpired)
            {
                lock (_gate)
                {
                    FinishInitialization(error);
                    SetStatus(HistoryStorageAvailability.Stopped, HistoryStorageFailure.Unexpected, error.Message);
                }
                NotifySubscribers(StorageError, error);
            }
        }
        finally
        {
            try
            {
                connection?.Dispose();
                using var readConnection = new SqliteConnection(_readConnectionString);
                SqliteConnection.ClearPool(readConnection);
            }
            finally
            {
                lock (_gate)
                {
                    if (!_stopRequested)
                        AbandonPendingRequests();
                    else
                        SetStoppedOnShutdown();

                    FinishInitialization(new ObjectDisposedException(nameof(SqliteTelemetryStore)));
                    CompleteWaiters(HistoryFlushResult.Stopped);
                }
            }
        }
    }

    private SqliteConnection OpenWriter()
    {
        CheckWriteDeadline();
        BeforeWriterOpen?.Invoke();
        CheckWriteDeadline();
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        CheckWriteDeadline();
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            ExecuteSchema(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task<bool> WaitForRetryAsync(RetryKind kind, TimeSpan delay)
    {
        if (!Volatile.Read(ref _stopRequested))
        {
            try
            {
                await Task.Delay(delay, _retryClock, _stopSignal.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (_stopSignal.IsCancellationRequested)
            {
            }
        }

        if (kind != RetryKind.Transient || ShutdownExpired)
            return false;

        var remaining = ShutdownTimeout - _clock.GetElapsedTime(_shutdownStarted);
        if (remaining <= TimeSpan.Zero)
            return false;
        await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250, remaining.TotalMilliseconds)), _clock).ConfigureAwait(false);
        return !ShutdownExpired;
    }

    internal static (RetryKind Kind, HistoryStorageFailure Reason) ClassifyFailure(Exception error, bool request)
    {
        if (error is SqliteException sqlite)
        {
            return sqlite.SqliteErrorCode switch
            {
                5 or 6 or 15 or 17 => (RetryKind.Transient, HistoryStorageFailure.Contention),
                10 when sqlite.SqliteExtendedErrorCode is 3850 or 2314 or 2826 or 5130 =>
                    (RetryKind.Transient, HistoryStorageFailure.Contention), // LOCK, RDLOCK, BLOCKED, SHMLOCK
                10 => (RetryKind.Recoverable, HistoryStorageFailure.InputOutput),
                3 or 8 or 14 or 23 => (RetryKind.Recoverable, HistoryStorageFailure.Access),
                13 => (RetryKind.Recoverable, HistoryStorageFailure.Capacity),
                11 or 26 => (RetryKind.Terminal, HistoryStorageFailure.Corrupt),
                18 or 19 or 20 when request => (RetryKind.Request, HistoryStorageFailure.None),
                _ => (RetryKind.Terminal, HistoryStorageFailure.Unexpected),
            };
        }

        return error switch
        {
            UnsupportedHistorySchema => (RetryKind.Terminal, HistoryStorageFailure.UnsupportedSchema),
            UnauthorizedAccessException => (RetryKind.Recoverable, HistoryStorageFailure.Access),
            IOException io when (io.HResult & 0xFFFF) is 32 or 33 => (RetryKind.Transient, HistoryStorageFailure.Contention),
            IOException io when (io.HResult & 0xFFFF) is 39 or 112 => (RetryKind.Recoverable, HistoryStorageFailure.Capacity),
            IOException => (RetryKind.Recoverable, HistoryStorageFailure.Access),
            _ => (RetryKind.Terminal, HistoryStorageFailure.Unexpected),
        };
    }

    private static TimeSpan NextRetryDelay(RetryKind kind, RetryKind? previous, TimeSpan delay)
    {
        var (initial, maximum) = kind == RetryKind.Transient ? (250, 15_000) : (30_000, 300_000);
        return TimeSpan.FromMilliseconds(previous == kind ? Math.Min(delay.TotalMilliseconds * 2, maximum) : initial);
    }

    private FlushWaiter[] TakeReadyWaiters()
    {
        if (_flushWaiters.Count == 0)
            return [];

        var oldestSequence = _queue.First?.Value.Sequence ?? (_sequence + 1);
        List<FlushWaiter>? rollups = null;
        foreach (var waiter in _flushWaiters)
        {
            if (waiter.Sequence >= oldestSequence || waiter.Completion.Task.IsCompleted)
                continue;
            if (waiter.IncludeRollups && _pendingRollups != 0)
                (rollups ??= []).Add(waiter);
            else
                waiter.Completion.TrySetResult(HistoryFlushResult.Completed);
        }
        return rollups?.ToArray() ?? [];
    }

    private static void FinishRollupWaiters(FlushWaiter[] waiters, HistoryFlushResult result)
    {
        foreach (var waiter in waiters)
            waiter.Completion.TrySetResult(result);
    }

    private void CompleteWaiters(HistoryFlushResult result)
    {
        foreach (var waiter in _flushWaiters)
            waiter.Completion.TrySetResult(result);
        _flushWaiters.Clear();
    }

    private void FinishInitialization(Exception? error)
    {
        _initialization?.TrySetResult(error);
        _initialization = null;
    }

    private void WakeWriter()
    {
        _wake?.TrySetResult();
        _wake = null;
    }

    private void FinishRequest(HistoryWriteRequest request, bool lost)
    {
        if (!ReferenceEquals(_inFlight, request))
            return;

        _inFlight = null;
        _pendingCounts[(int)request.Kind]--;
        if (lost)
            Lose(request.Kind);
    }

    private HistoryLossCounts PendingCounts() => new(
        _pendingCounts[(int)WriteKind.Snapshot],
        _pendingCounts[(int)WriteKind.Health],
        _pendingCounts[(int)WriteKind.Event]);

    private void AbandonPendingRequests()
    {
        var pending = PendingCounts();
        var losses = _status.Losses;
        _queue.Clear();
        _inFlight = null;
        Array.Clear(_pendingCounts);
        _status = _status with { Losses = new(
            losses.Snapshots + pending.Snapshots,
            losses.HealthObservations + pending.HealthObservations,
            losses.Events + pending.Events) };
        NotifyLosses();
    }

    private void Lose(WriteKind kind)
    {
        var losses = _status.Losses;
        _status = _status with { Losses = kind switch
        {
            WriteKind.Snapshot => losses with { Snapshots = losses.Snapshots + 1 },
            WriteKind.Health => losses with { HealthObservations = losses.HealthObservations + 1 },
            _ => losses with { Events = losses.Events + 1 },
        } };
        NotifyLosses();
    }

    private void SetStoppedOnShutdown()
    {
        if (_status.Availability != HistoryStorageAvailability.Stopped)
            SetStatus(HistoryStorageAvailability.Stopped, HistoryStorageFailure.Shutdown);
    }

    private void SetStatus(HistoryStorageAvailability availability, HistoryStorageFailure failure = HistoryStorageFailure.None, string? detail = null)
    {
        if (_status.Availability == HistoryStorageAvailability.Stopped ||
            _status.Availability == availability && _status.Failure == failure)
            return;

        _status = _status with { Availability = availability, Failure = failure, Detail = detail };
        ScheduleStatusNotification();
    }

    private void SetRollupWritePending(bool pending)
    {
        lock (_gate)
        {
            if (_status.RollupWritePending == pending)
                return;

            _status = _status with { RollupWritePending = pending };
            ScheduleStatusNotification();
        }
    }

    private void NotifyLosses()
    {
        if (_stopRequested || _status.Losses.Total == _lastNotifiedLoss || _lossNotificationTimer is not null)
            return;

        _lossNotificationTimer = _clock.CreateTimer(_ => PublishLosses(), null, LossNotificationInterval, Timeout.InfiniteTimeSpan);
    }

    private void PublishLosses()
    {
        lock (_gate)
        {
            _lossNotificationTimer?.Dispose();
            _lossNotificationTimer = null;
            if (!_stopRequested && _status.Losses.Total != _lastNotifiedLoss)
                ScheduleStatusNotification();
        }
    }

    private void ScheduleStatusNotification()
    {
        _lastNotifiedLoss = _status.Losses.Total;
        _notification = _status;
        if (!_notificationScheduled)
        {
            _notificationScheduled = true;
            _ = Task.Run(PublishStatus);
        }
    }

    private void PublishStatus()
    {
        while (true)
        {
            HistoryStorageStatus status;
            lock (_gate)
            {
                if (_notification is null)
                {
                    _notificationScheduled = false;
                    return;
                }

                status = _notification;
                _notification = null;
            }

            NotifySubscribers(StatusChanged, status);
        }
    }

    private static void NotifySubscribers<T>(Action<T>? subscribers, T value)
    {
        if (subscribers is null)
            return;

        foreach (Action<T> subscriber in subscribers.GetInvocationList())
        {
            try { subscriber(value); }
            catch (Exception) { } // Subscriber errors cannot interrupt storage or delivery to other subscribers.
        }
    }

    internal enum RetryKind { Transient, Recoverable, Terminal, Request }
    private enum WriteKind { Snapshot, Health, Event }

    private abstract record HistoryWriteRequest(WriteKind Kind)
    {
        public long Sequence { get; set; }
    }

    private sealed record SnapshotWriteRequest(UpsSnapshot Snapshot, string DeviceId) : HistoryWriteRequest(WriteKind.Snapshot);
    private sealed record EventWriteRequest(UpsEvent Event, string DeviceId) : HistoryWriteRequest(WriteKind.Event);
    private sealed record HealthWriteRequest(BatteryHealthObservation Observation) : HistoryWriteRequest(WriteKind.Health);
    private sealed record FlushWaiter(long Sequence, bool IncludeRollups)
    {
        public TaskCompletionSource<HistoryFlushResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class UnsupportedHistorySchema(long version)
        : InvalidOperationException($"Unsupported history schema version {version}.");

    private sealed class WriteFailure(Exception cause, bool retrySafe, bool mayHaveCommitted)
        : Exception(cause.Message, cause)
    {
        public bool RetrySafe { get; } = retrySafe;
        public bool MayHaveCommitted { get; } = mayHaveCommitted;
    }
}
