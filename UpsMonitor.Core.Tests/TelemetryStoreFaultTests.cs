using System.Diagnostics;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using UpsMonitor.App;
using UpsMonitor.Core;
using UpsMonitor.Infrastructure;

internal static class TelemetryStoreFaultTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 12, 11, 8, 0, 0, TimeSpan.Zero);
    private static readonly UpsDeviceInfo First = new("test-a", 0x0764, 1, "Test", "UPS", "A", 0x84, 4, 64, 64);
    private static readonly UpsDeviceInfo Second = First with { DevicePath = "test-b", SerialNumber = "B" };
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(8);

    public static void ParentPathRecovery() => InTemporaryDirectory(async paths =>
    {
        var parent = Path.GetDirectoryName(paths.TelemetryDatabaseFile)!;
        Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
        File.WriteAllText(parent, "blocked");
        var clock = new TimerClock();
        await using var store = NewStore(paths, clock);
        await ExpectAsync<IOException>(() => store.InitializeAsync());
        Equal(HistoryStorageFailure.Access, store.Status.Failure);
        Equal(HistoryFlushResult.Unavailable, await store.FlushAsync());
        Equal(HistoryReadAvailability.Unavailable, await store.PrepareReadAsync());
        var read = await ExpectAsync<HistoryReadUnavailableException>(() => store.QueryEventsAsync(new()));
        Equal(HistoryReadAvailability.Unavailable, read.Availability);
        var firstRetry = await clock.NextAsync(30);
        store.Start();
        await store.WriteAsync(Snapshot(First, 0), default);
        var nextAttempt = store.InitializeAsync();
        Check(!nextAttempt.IsCompleted, "Initialize should wait for the next attempt without advancing its backoff.");
        firstRetry.Fire();
        await ExpectAsync<IOException>(() => nextAttempt);
        var secondRetry = await clock.NextAsync(60);
        File.Delete(parent);
        nextAttempt = store.InitializeAsync();
        secondRetry.Fire();
        await nextAttempt.WaitAsync(TestTimeout);
        Equal(HistoryStorageAvailability.Available, store.Status.Availability);
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        Equal(1L, (await store.GetStatisticsAsync()).SampleCount);
    });

    public static void LockedStartup() => InTemporaryDirectory(async paths =>
    {
        using var blocker = Open(paths);
        Execute(blocker, "BEGIN EXCLUSIVE;");
        var clock = new TimerClock();
        await using var store = NewStore(paths, clock);
        var elapsed = Stopwatch.StartNew();
        var trial = store.InitializeAsync();
        Check(elapsed.Elapsed < TimeSpan.FromSeconds(3) && !trial.IsCompleted,
            $"Initialize blocked for {elapsed.Elapsed}.");
        using (var cancellation = new CancellationTokenSource())
        {
            var canceledWaiter = store.InitializeAsync(cancellation.Token);
            cancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => canceledWaiter);
        }
        var fault = await ExpectAsync<SqliteException>(() => trial.WaitAsync(TestTimeout));
        Check(fault.SqliteErrorCode is 5 or 6, $"Unexpected lock error {fault.SqliteErrorCode}.");
        Check(elapsed.Elapsed >= TimeSpan.FromMilliseconds(750) && elapsed.Elapsed < TimeSpan.FromSeconds(3),
            $"SQLite lock wait was {elapsed.Elapsed}.");
        Equal(HistoryStorageFailure.Contention, store.Status.Failure);
        var retry = await clock.NextAsync(0.25);
        Execute(blocker, "ROLLBACK;");
        var recovery = store.InitializeAsync();
        retry.Fire();
        await recovery.WaitAsync(TestTimeout);
        Equal(HistoryStorageAvailability.Available, store.Status.Availability);
    });

    public static void StartBackfillsAfterRecovery() => InTemporaryDirectory(async paths =>
    {
        var parent = Path.GetDirectoryName(paths.TelemetryDatabaseFile)!;
        Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
        File.WriteAllText(parent, "blocked");
        var clock = new TimerClock();
        await using var store = NewStore(paths, clock);
        var config = new AppConfiguration();
        var observation = Snapshot(First, 0);
        var record = new OfficialHealthRecord { RecordedAt = observation.Timestamp, HealthPercent = 80 };
        config.BatteryHealth.Profiles.Add(new BatteryHealthProfile
        {
            DeviceId = UpsDeviceIdentity.Create(First),
            OfficialHealthRecords = [record],
        });
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saves = 0;
        using var vm = new BatteryHealthViewModel(config,
            _ => { Interlocked.Increment(ref saves); saved.TrySetResult(); return Task.CompletedTask; },
            store, action => { action(); return Task.CompletedTask; }, _ => { }, e => saved.TrySetException(e), () => { });

        vm.Initialize();
        store.Start();
        var retry = await clock.NextAsync(30);
        Check(!record.ContextBackfillAttempted && saves == 0, "An unavailable store cannot complete backfill.");

        File.Delete(parent);
        await store.WriteAsync(observation, default);
        retry.Fire();
        await saved.Task.WaitAsync(TestTimeout);
        Check(record.ContextBackfillAttempted && record.Context?.InputVoltage == observation.InputVoltage,
            "Backfill must read and record context once the store becomes available.");
        Equal(1, saves);
    });

    public static void SingleWriter() => InTemporaryDirectory(async paths =>
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var openings = 0;
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration())
        {
            BeforeWriterOpen = () =>
            {
                Interlocked.Increment(ref openings);
                entered.TrySetResult();
                gate.Wait(TestTimeout);
            },
        };
        try
        {
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(store.Start)));
            await entered.Task.WaitAsync(TestTimeout);
            await store.WriteAsync(Snapshot(First, 0), default);
            var initializations = Enumerable.Range(0, 8).Select(_ => store.InitializeAsync()).ToArray();
            var flushes = Enumerable.Range(0, 8).Select(_ => store.FlushAsync()).ToArray();
            var disposal = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => await store.DisposeAsync())).ToArray();
            await WaitUntilAsync(() => store.ReadAvailability == HistoryReadAvailability.Stopped);
            store.Start();
            gate.Set();
            await Task.WhenAll(disposal).WaitAsync(TestTimeout);
            await Task.WhenAll(initializations).WaitAsync(TestTimeout);
            Check((await Task.WhenAll(flushes)).All(r => r is HistoryFlushResult.Completed or HistoryFlushResult.Stopped),
                "Flush waiters must be released when the writer exits.");
            Equal(1, openings);
            Equal(HistoryFlushResult.Stopped, await store.FlushAsync());
            Check((await store.StopAsync()).WriterStopped, "The normal stop must close the SQLite connection.");
            File.Move(store.DatabasePath, store.DatabasePath + ".moved");
        }
        finally
        {
            gate.Set();
        }
    });

    public static void QueuePriorityAndFlush() => InTemporaryDirectory(async paths =>
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration(), TimeProvider.System, new(5, 2, 1))
        {
            BeforeWriterOpen = () =>
            {
                entered.TrySetResult();
                gate.Wait(TestTimeout);
            },
        };
        try
        {
            await store.WriteAsync(Snapshot(First, 1), default);
            await store.WriteAsync(Snapshot(First, 2), default);
            await store.WriteAsync(Snapshot(First, 3), default); // drops snapshot 1 at its kind limit
            await store.WriteAsync(Event(1), default);
            await store.RecordBatteryHealthAsync(Health(1));
            await store.RecordBatteryHealthAsync(Health(2)); // drops health 1 at its kind limit
            await store.WriteAsync(Snapshot(Second, 4), default); // drops snapshot 2
            for (var i = 2; i <= 5; i++) // drops snapshots 3 and 4, then health 2
                await store.WriteAsync(Event(i), default);

            var rejection = await ExpectAsync<UpsEventSinkWriteException>(
                () => new CompositeUpsEventSink(store).WriteAsync(Event(6), default));
            Equal(typeof(SqliteTelemetryStore), rejection.Failures.Single().SinkType);
            Check(rejection.Failures.Single().Error is HistoryEventRejectedException { StoreStopped: false },
                "A full queue must return a localizable history rejection.");
            Equal(new HistoryLossCounts(4, 2, 1), store.Status.Losses);

            using var cancellation = new CancellationTokenSource();
            var canceled = store.FlushAsync(cancellation.Token);
            await entered.Task.WaitAsync(TestTimeout);
            cancellation.Cancel();
            Equal(HistoryFlushResult.Canceled, await canceled.WaitAsync(TestTimeout));
            Equal(HistoryFlushResult.TimedOut,
                await store.FlushAsync(TimeSpan.FromMilliseconds(60), includeRollups: true, default));

            var waiters = Enumerable.Range(0, 32)
                .Select(_ => store.FlushAsync(TimeSpan.FromSeconds(3), includeRollups: true, default)).ToArray();
            Equal(HistoryFlushResult.TooManyWaiters, await store.FlushAsync());
            gate.Set();
            Check((await Task.WhenAll(waiters).WaitAsync(TestTimeout)).All(r => r == HistoryFlushResult.Completed),
                "A full queue must still allow a Flush.");
            using var database = Open(paths);
            using var events = database.CreateCommand();
            events.CommandText = "SELECT device_id, message FROM ups_events ORDER BY id;";
            using var rows = events.ExecuteReader();
            for (var i = 1; i <= 5; i++)
            {
                Check(rows.Read(), $"Event {i} should have been saved.");
                Equal(UpsDeviceIdentity.Create(i == 1 ? First : Second), rows.GetString(0));
                Equal(Event(i).Message, rows.GetString(1));
            }
            Check(!rows.Read(), "A rejected event was written.");
            Equal(0L, Scalar(database, "SELECT COUNT(*) FROM telemetry_samples;"));
            Equal(0L, Scalar(database, "SELECT COUNT(*) FROM battery_health_observations;"));
        }
        finally
        {
            gate.Set();
        }
    });

    public static void CorruptAndUnsupportedArePreserved() => InTemporaryDirectory(async paths =>
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.TelemetryDatabaseFile)!);
        var bytes = new byte[512];
        new Random(13).NextBytes(bytes);
        File.WriteAllBytes(paths.TelemetryDatabaseFile, bytes);
        await CheckStoppedAsync(HistoryStorageFailure.Corrupt, paths);
        Check(File.ReadAllBytes(paths.TelemetryDatabaseFile).SequenceEqual(bytes), "The corrupt file changed.");

        File.Move(paths.TelemetryDatabaseFile, paths.TelemetryDatabaseFile + ".original");
        using (var database = Open(paths))
            Execute(database, "PRAGMA user_version=3;");
        bytes = File.ReadAllBytes(paths.TelemetryDatabaseFile);
        await CheckStoppedAsync(HistoryStorageFailure.UnsupportedSchema, paths);
        Check(File.ReadAllBytes(paths.TelemetryDatabaseFile).SequenceEqual(bytes), "The unsupported database changed.");
    });

    private static async Task CheckStoppedAsync(HistoryStorageFailure expected, AppPaths paths)
    {
        var openings = 0;
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration())
        {
            BeforeWriterOpen = () => Interlocked.Increment(ref openings),
        };
        await ExpectAsync<InvalidOperationException>(async () =>
        {
            try { await store.InitializeAsync(); }
            catch (SqliteException error) { throw new InvalidOperationException(error.Message, error); }
        });
        Equal(HistoryStorageAvailability.Stopped, store.Status.Availability);
        Equal(expected, store.Status.Failure);
        Equal(HistoryFlushResult.Stopped, await store.FlushAsync());
        Equal(HistoryReadAvailability.Unavailable, store.ReadAvailability);
        store.Start();
        Equal(1, openings);
    }

    public static void FailedMigrationRollsBack() => InTemporaryDirectory(async paths =>
    {
        using (var database = Open(paths))
            Execute(database, "CREATE TABLE telemetry_samples (timestamp_utc_ms INTEGER); PRAGMA user_version=1;");
        await using var store = NewStore(paths);
        await ExpectAsync<SqliteException>(() => store.InitializeAsync());
        Equal(HistoryStorageAvailability.Stopped, store.Status.Availability);
        using var verify = Open(paths);
        Equal(1L, Scalar(verify, "PRAGMA user_version;"));
        Equal(0L, Scalar(verify, "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_telemetry_samples_time';"));
    });

    public static void CommittedReadsAndExportDeadline() => InTemporaryDirectory(async paths =>
    {
        var clock = new TimerClock();
        await using var store = NewStore(paths, clock);
        await store.InitializeAsync();
        await store.WriteAsync(Snapshot(First, 0), default);
        await store.WriteAsync(Event(0), default);
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        using var blocker = Open(paths);
        Execute(blocker, "BEGIN IMMEDIATE;");
        await store.WriteAsync(Event(1), default);
        var attempt = await clock.NextAsync(0.25);
        Equal(HistoryStorageAvailability.Retrying, store.Status.Availability);

        var events = await store.QueryEventsAsync(new()).WaitAsync(TimeSpan.FromSeconds(3));
        Equal(Event(0).Message, events.Events.Single().Message);
        Equal(1L, (await store.GetStatisticsAsync()).SampleCount);
        var destination = Path.Combine(Path.GetDirectoryName(paths.TelemetryDatabaseFile)!, "export.csv");
        File.WriteAllText(destination, "keep this file");
        var error = await ExpectAsync<HistoryExportUnavailableException>(() =>
            ExportOperation.TelemetryAsync(store, destination, TelemetryExportFormat.Csv, Anchor.AddMinutes(-1), Anchor.AddMinutes(1)));
        Equal(HistoryFlushResult.TimedOut, error.Result);
        Equal("keep this file", File.ReadAllText(destination));

        Execute(blocker, "ROLLBACK;");
        attempt.Fire();
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        Equal(2L, Scalar(blocker, "SELECT COUNT(*) FROM ups_events;"));
        Equal(HistoryStorageAvailability.Available, store.Status.Availability);
        Equal(0L, store.Status.Losses.Total);
    });

    public static void RequestConstraintDoesNotBlockFollowingWrites() => InTemporaryDirectory(async paths =>
    {
        await using var store = NewStore(paths);
        await store.InitializeAsync();
        using var database = Open(paths);
        Execute(database, """
            CREATE TRIGGER reject_one BEFORE INSERT ON ups_events WHEN NEW.message = 'event-1'
            BEGIN SELECT RAISE(ABORT, 'synthetic event failure'); END;
            """);
        await store.WriteAsync(Snapshot(First, 0), default);
        await store.WriteAsync(Event(1), default);
        await store.WriteAsync(Event(2), default);
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        Equal(new HistoryLossCounts(0, 0, 1), store.Status.Losses);
        Equal(HistoryStorageAvailability.Available, store.Status.Availability);
        Equal(Event(2).Message, (await store.QueryEventsAsync(new())).Events.Single().Message);
    });

    public static void PendingRollupsDoNotBlockRawExport() => InTemporaryDirectory(async paths =>
    {
        await using var store = NewStore(paths);
        await store.InitializeAsync();
        await store.WriteAsync(Snapshot(First, 0), default);
        await store.WriteAsync(Event(1), default);
        Equal(HistoryFlushResult.Completed, await store.FlushDataAsync(default));
        using var database = Open(paths);
        Execute(database, """
            CREATE TRIGGER reject_rollup BEFORE INSERT ON telemetry_rollups_1m
            BEGIN SELECT RAISE(ABORT, 'synthetic rollup failure'); END;
            """);
        Equal(HistoryFlushResult.Unavailable, await store.FlushAsync());
        Check(store.Status.RollupWritePending, "A failed rollup must be shown as pending.");
        Equal(Event(1).Message, (await store.QueryEventsAsync(new())).Events.Single().Message);
        var destination = Path.Combine(paths.SharedDirectory, "raw.csv");
        await ExportOperation.TelemetryAsync(store, destination, TelemetryExportFormat.Csv, Anchor.AddMinutes(-1), Anchor.AddMinutes(1));
        Equal(2, File.ReadLines(destination).Count());
        Execute(database, "DROP TRIGGER reject_rollup;");
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        Check(!store.Status.RollupWritePending, "Successful rollup must clear the pending status.");
        Equal(1L, Scalar(database, "SELECT MAX(sample_count) FROM telemetry_rollups_1m;"));
    });

    public static void BoundaryRollupRejectionKeepsSamples() => InTemporaryDirectory(async paths =>
    {
        await using var store = NewStore(paths);
        await store.InitializeAsync();
        await store.WriteAsync(BoundarySnapshot(59, 100, ac: true), default);
        Equal(HistoryFlushResult.Completed, await store.FlushDataAsync(default));
        using var database = Open(paths);
        Execute(database, """
            CREATE TRIGGER reject_rollup BEFORE INSERT ON telemetry_rollups_1m
            BEGIN SELECT RAISE(ABORT, 'synthetic rollup failure'); END;
            """);

        await store.WriteAsync(BoundarySnapshot(60, 101, ac: false), default);
        await store.WriteAsync(BoundarySnapshot(61, 101, ac: false), default);
        Equal(HistoryFlushResult.Completed, await store.FlushDataAsync(default));
        Equal(HistoryStorageAvailability.Available, store.Status.Availability);
        Check(store.Status.RollupWritePending, "The rejected aggregate must be shown as missing.");
        Equal(0L, store.Status.Losses.Total);
        VerifyBoundaryRows(database);

        Execute(database, "DROP TRIGGER reject_rollup;");
        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        Equal(0L, RollupSampleCount(database, Anchor));
        Equal(2L, RollupSampleCount(database, Anchor.AddMinutes(1)));
    });

    public static void BoundarySnapshotRetriesExactlyOnce() => InTemporaryDirectory(async paths =>
    {
        var clock = new TimerClock();
        await using var store = NewStore(paths, clock);
        await store.InitializeAsync();
        await store.WriteAsync(BoundarySnapshot(59, 100, ac: true), default);
        Equal(HistoryFlushResult.Completed, await store.FlushDataAsync(default));

        using var blocker = Open(paths);
        Execute(blocker, "BEGIN IMMEDIATE;");
        await store.WriteAsync(BoundarySnapshot(60, 101, ac: false), default);
        await store.WriteAsync(BoundarySnapshot(61, 101, ac: false), default);
        var retry = await clock.NextAsync(0.25);
        Equal(HistoryStorageAvailability.Retrying, store.Status.Availability);
        Check(!store.Status.RollupWritePending, "A locked snapshot before any rollup write must not mark rollups pending.");
        Execute(blocker, "ROLLBACK;");
        retry.Fire();

        Equal(HistoryFlushResult.Completed, await store.FlushAsync());
        VerifyBoundaryRows(blocker);
        Equal(1L, RollupSampleCount(blocker, Anchor));
        Equal(2L, RollupSampleCount(blocker, Anchor.AddMinutes(1)));
        Equal(0L, store.Status.Losses.Total);
    });

    public static void LossNotificationPublishesFinalCount() => InTemporaryDirectory(async paths =>
    {
        var clock = new TimerClock();
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration(), clock, HistoryQueueLimits.Default);
        var statuses = Channel.CreateUnbounded<HistoryStorageStatus>();
        store.StatusChanged += status => statuses.Writer.TryWrite(status);

        await store.WriteAsync(Event(1), default);
        await store.WriteAsync(Event(2), default);
        var timer = await clock.NextAsync(5);
        Check(!statuses.Reader.TryRead(out _), "Losses must wait for the batch interval.");
        timer.Fire();
        Equal(new HistoryLossCounts(0, 0, 2), (await statuses.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout)).Losses);

        await store.WriteAsync(Event(3), default);
        timer = await clock.NextAsync(5);
        timer.Fire();
        Equal(new HistoryLossCounts(0, 0, 3), (await statuses.Reader.ReadAsync().AsTask().WaitAsync(TestTimeout)).Losses);
    });

    public static void ShutdownUnderLock() => InTemporaryDirectory(async paths =>
    {
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration(), TimeProvider.System, new(2, 1, 1));
        await store.InitializeAsync();
        using var blocker = Open(paths);
        Execute(blocker, "BEGIN IMMEDIATE;");
        await store.WriteAsync(Snapshot(First, 0), default);
        await store.WriteAsync(Event(1), default);
        await WaitUntilAsync(() => store.Status.Availability == HistoryStorageAvailability.Retrying);
        await store.WriteAsync(Snapshot(Second, 2), default);
        Equal(new HistoryLossCounts(1, 0, 0), store.Status.Losses);
        var request = store.FlushAsync();
        var elapsed = Stopwatch.StartNew();
        var result = await store.StopAsync().WaitAsync(TestTimeout);
        Check(elapsed.Elapsed < TimeSpan.FromSeconds(3), $"Shutdown budget exceeded ({elapsed.Elapsed}).");
        Equal(2L, result.Unprocessed.Total);
        Equal(HistoryFlushResult.Stopped, await request);
        Execute(blocker, "ROLLBACK;");
        await store.WriterCompletion.WaitAsync(TestTimeout);
        Equal(0L, Scalar(blocker, "SELECT COUNT(*) FROM telemetry_samples;"));
        Equal(0L, Scalar(blocker, "SELECT COUNT(*) FROM ups_events;"));
    });

    public static void ShutdownDuringStalledOpen() => InTemporaryDirectory(async paths =>
    {
        using var gate = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration())
        {
            BeforeWriterOpen = () =>
            {
                entered.TrySetResult();
                gate.Wait(TestTimeout);
            },
        };
        try
        {
            var initialize = store.InitializeAsync();
            await entered.Task.WaitAsync(TestTimeout);
            await store.WriteAsync(Snapshot(First, 0), default);
            var flush = store.FlushAsync();
            var elapsed = Stopwatch.StartNew();
            var stop = await store.StopAsync().WaitAsync(TestTimeout);
            Check(!stop.WriterStopped && elapsed.Elapsed < TimeSpan.FromSeconds(3), "Stop waited for stalled I/O.");
            Equal(new HistoryLossCounts(1, 0, 0), stop.Unprocessed);
            await ExpectAsync<ObjectDisposedException>(() => initialize);
            Equal(HistoryFlushResult.Stopped, await flush);
            gate.Set();
            await store.WriterCompletion.WaitAsync(TestTimeout);
            Check(!File.Exists(paths.TelemetryDatabaseFile), "The writer opened a DB after the shutdown budget.");
        }
        finally
        {
            gate.Set();
        }
    });

    public static void ClassifiesAndLocalizesFailures()
    {
        Equal((SqliteTelemetryStore.RetryKind.Recoverable, HistoryStorageFailure.Capacity),
            SqliteTelemetryStore.ClassifyFailure(new SqliteException("FULL", 13), request: true));
        Equal((SqliteTelemetryStore.RetryKind.Recoverable, HistoryStorageFailure.Access),
            SqliteTelemetryStore.ClassifyFailure(new UnauthorizedAccessException("synthetic"), request: false));
        Equal((SqliteTelemetryStore.RetryKind.Recoverable, HistoryStorageFailure.InputOutput),
            SqliteTelemetryStore.ClassifyFailure(new SqliteException("IOERR", 10), request: true));
        Equal((SqliteTelemetryStore.RetryKind.Terminal, HistoryStorageFailure.Unexpected),
            SqliteTelemetryStore.ClassifyFailure(new SqliteException("DDL failure", 1), request: false));
        foreach (var code in new[] { 15, 17 })
            Equal((SqliteTelemetryStore.RetryKind.Transient, HistoryStorageFailure.Contention),
                SqliteTelemetryStore.ClassifyFailure(new SqliteException("synthetic", code), request: false));
        Equal(string.Empty, UiTextFormatting.HistoryStorage(
            new(HistoryStorageAvailability.Available, HistoryStorageFailure.None, null, default), "telemetry.db"));

        var previous = LocalizationManager.Language;
        try
        {
            var state = new HistoryStorageStatus(HistoryStorageAvailability.Stopped, HistoryStorageFailure.Corrupt,
                "synthetic error", new(1, 2, 3));
            LocalizationManager.Language = "ja-JP";
            var japanese = UiTextFormatting.HistoryStorage(state, "telemetry.db");
            Check(japanese.Contains("破損") && japanese.Contains("健全性 2") && japanese.Contains("telemetry.db"), japanese);
            LocalizationManager.Language = "en-US";
            var english = UiTextFormatting.HistoryStorage(state, "telemetry.db");
            Check(english.Contains("corrupt") && english.Contains("2 health observations") && english.Contains("telemetry.db"), english);
        }
        finally { LocalizationManager.Language = previous; }
    }

    private static SqliteTelemetryStore NewStore(AppPaths paths, TimeProvider? retryClock = null) =>
        new(paths, new HistoryConfiguration(), TimeProvider.System, HistoryQueueLimits.Default, retryClock);

    private static UpsSnapshot Snapshot(UpsDeviceInfo device, int second) => new()
    {
        Device = device, IsConnected = true, AcPresent = true, Timestamp = Anchor.AddSeconds(second), InputVoltage = 100,
    };

    private static UpsSnapshot BoundarySnapshot(int second, int raw, bool ac) => Snapshot(First, second) with
    {
        AcPresent = ac, Discharging = !ac, InputVoltage = raw,
        Telemetry =
        [
            new UpsTelemetryItem
            {
                Key = "synthetic-voltage", ReportType = "Input", ReportId = 1,
                UsagePage = 0x84, Usage = 0x30, UsagePageName = "Power Device", UsageName = "Voltage",
                LinkCollection = 0, CollectionPath = "UPS", IsReadable = true, HasValue = true,
                RawValue = raw, NumericValue = raw, DisplayValue = raw.ToString(CultureInfo.InvariantCulture),
                LogicalMinimum = 0, LogicalMaximum = 1_000, PhysicalMinimum = 0, PhysicalMaximum = 1_000,
                HidUnit = 0, UnitExponent = 0, BitSize = 16, ReportCount = 1, IsButton = false, IsVendorDefined = false,
            },
        ],
    };

    private static long RollupSampleCount(SqliteConnection database, DateTimeOffset bucket) =>
        Scalar(database, $"SELECT COALESCE(SUM(sample_count), 0) FROM telemetry_rollups_1m WHERE metric={(int)TelemetryMetric.InputVoltage} AND bucket_utc_ms={bucket.ToUnixTimeMilliseconds()};");

    private static void VerifyBoundaryRows(SqliteConnection database)
    {
        var boundary = Anchor.AddMinutes(1).ToUnixTimeMilliseconds();
        Equal(3L, Scalar(database, "SELECT COUNT(*) FROM telemetry_samples;"));
        Equal(2L, Scalar(database, "SELECT COUNT(*) FROM ups_state_changes;"));
        Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM ups_state_changes WHERE timestamp_utc_ms={boundary} AND power_state={(int)UpsPowerState.OnBattery};"));
        Equal(2L, Scalar(database, "SELECT COUNT(*) FROM raw_telemetry_values;"));
        Equal(1L, Scalar(database, $"SELECT COUNT(*) FROM raw_telemetry_values WHERE timestamp_utc_ms={boundary} AND raw_value=101;"));
    }

    private static UpsEvent Event(int second) => new(
        Anchor.AddSeconds(second), UpsEventType.PowerLost, $"event-{second}", UpsPowerState.Online, UpsPowerState.OnBattery);

    private static BatteryHealthObservation Health(int second) => new()
    {
        DeviceId = UpsDeviceIdentity.Create(First), Timestamp = Anchor.AddSeconds(second), HealthPercent = 90 + second,
        Status = default, Method = default, Confidence = default, VendorCategory = default, ReplacementStatus = default,
    };

    private static SqliteConnection Open(AppPaths paths)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(paths.TelemetryDatabaseFile)!);
        var database = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = paths.TelemetryDatabaseFile, Pooling = false, DefaultTimeout = 1,
        }.ToString());
        database.Open();
        return database;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void InTemporaryDirectory(Func<AppPaths, Task> run)
    {
        var root = Path.Combine(Path.GetTempPath(), $"UpsMonitorHistoryFaultTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try { run(new AppPaths(Path.Combine(root, "data"))).GetAwaiter().GetResult(); }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task<T> ExpectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Check(elapsed.Elapsed < TestTimeout, "Timed out waiting for store state.");
            await Task.Delay(10);
        }
    }

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, got {actual}.");

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private sealed class TimerClock : TimeProvider
    {
        private readonly Channel<ManualTimer> _timers = Channel.CreateUnbounded<ManualTimer>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime);
            _timers.Writer.TryWrite(timer);
            return timer;
        }

        public async Task<ManualTimer> NextAsync(double seconds)
        {
            using var timeout = new CancellationTokenSource(TestTimeout);
            var timer = await _timers.Reader.ReadAsync(timeout.Token);
            Equal(TimeSpan.FromSeconds(seconds), timer.Delay);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan delay) : ITimer
    {
        public TimeSpan Delay { get; } = delay;
        private TimerCallback? _callback = callback;
        public void Fire() => Interlocked.Exchange(ref _callback, null)?.Invoke(state);
        public void Dispose() => Interlocked.Exchange(ref _callback, null);
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
    }
}
