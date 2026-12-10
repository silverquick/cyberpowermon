using Microsoft.Data.Sqlite;
using UpsMonitor.App;
using UpsMonitor.Core;
using UpsMonitor.Infrastructure;

internal static class EventSinkTests
{
    private static readonly UpsEvent PowerLost = new(
        new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero),
        UpsEventType.PowerLost, "Synthetic outage", UpsPowerState.Online, UpsPowerState.OnBattery);
    private static readonly UpsEvent PowerRestored = new(
        PowerLost.Timestamp.AddSeconds(1), UpsEventType.PowerRestored, "Synthetic recovery",
        UpsPowerState.OnBattery, UpsPowerState.Online);

    public static void FileFailure() => InTemporaryDirectory(async paths =>
    {
        await using var store = new SqliteTelemetryStore(paths, new HistoryConfiguration());
        await store.InitializeAsync();
        await File.WriteAllTextAsync(paths.LogsDirectory, "Block directory creation");
        using var file = new FileUpsEventSink(paths);
        var provider = new TestAlertUpsProvider();
        var online = new UpsSnapshot
        {
            Timestamp = PowerLost.Timestamp.AddSeconds(-1), IsConnected = true,
            Device = provider.Device, AcPresent = true,
        };
        var onBattery = online with { Timestamp = PowerLost.Timestamp, AcPresent = false };
        var restored = online with { Timestamp = PowerRestored.Timestamp };
        provider.CurrentSnapshot = online;

        var sink = new CompositeUpsEventSink(file, store);
        await using var engine = new UpsMonitorEngine(provider, sink, 250, TimeSpan.FromMinutes(2), store);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<Exception>();
        engine.SnapshotUpdated += snapshot =>
        {
            if (snapshot == online)
            {
                provider.CurrentSnapshot = onBattery;
            }
            else if (snapshot == onBattery)
            {
                provider.CurrentSnapshot = restored;
            }
        };
        engine.MonitorError += exception =>
        {
            errors.Add(exception);
            if (errors.Count == 3)
            {
                notified.TrySetResult();
            }
        };
        engine.Start();
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await engine.StopAsync();
        await store.FlushAsync();

        // Read the raw rows because the saved-event query deduplicates them for display.
        await using var connection = new SqliteConnection(store.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT event_type FROM ups_events ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync();
        var saved = new List<UpsEventType>();
        while (await reader.ReadAsync())
        {
            saved.Add((UpsEventType)reader.GetInt32(0));
        }

        Check(saved.SequenceEqual([UpsEventType.UpsReconnected, UpsEventType.PowerLost, UpsEventType.PowerRestored]),
            $"Expected one SQLite row per event in detection order. Saved {saved.Count} rows.");
        Check(errors.Count == 3 && errors.All(error => error is UpsEventSinkWriteException
        {
            Failures: [{ SinkType: var type, Error: IOException }]
        } && type == typeof(FileUpsEventSink)), "Expected one daily log error notification per event.");
    });

    public static void LastSinkFailure() => InTemporaryDirectory(async paths =>
    {
        using var file = new FileUpsEventSink(paths);
        var failure = new IOException("Synthetic last-sink failure");
        var failing = new DelegateSink((_, _) => Task.FromException(failure));
        var sink = new CompositeUpsEventSink(file, failing);

        foreach (var upsEvent in new[] { PowerLost, PowerRestored })
        {
            var exception = await ExpectException<UpsEventSinkWriteException>(() => sink.WriteAsync(upsEvent, default));
            Check(exception.Failures.SequenceEqual([new UpsEventSinkFailure(failing.GetType(), failure)]),
                "Expected only the last sink's original error.");
        }

        var log = Path.Combine(paths.LogsDirectory, $"ups-{PowerLost.Timestamp:yyyy-MM-dd}.log");
        var lines = await File.ReadAllLinesAsync(log);
        Check(lines.Length == 2 && lines[0].Contains("[PowerLost]", StringComparison.Ordinal)
            && lines[1].Contains("[PowerRestored]", StringComparison.Ordinal),
            "Expected each event to be written to the daily log once in order.");
    });

    public static void BothSinksFail() => InTemporaryDirectory(async paths =>
    {
        Directory.CreateDirectory(paths.SharedDirectory);
        await File.WriteAllTextAsync(paths.LogsDirectory, "Block directory creation");
        using var file = new FileUpsEventSink(paths);
        var store = new SqliteTelemetryStore(paths, new HistoryConfiguration());
        await store.DisposeAsync();
        var sink = new CompositeUpsEventSink(file, store);

        var failure = await ExpectException<UpsEventSinkWriteException>(() => sink.WriteAsync(PowerLost, default));
        Check(failure.Failures is
        [
            { SinkType: var first, Error: IOException },
            { SinkType: var second, Error: ObjectDisposedException }
        ] && first == typeof(FileUpsEventSink) && second == typeof(SqliteTelemetryStore),
            "Expected both sink types and original errors in registration order.");
        Check(failure.InnerExceptions.SequenceEqual(failure.Failures.Select(item => item.Error)),
            "Expected the aggregate to include both original exceptions.");

        CheckLocalizedError(failure,
            [$"日別イベントログ：{failure.InnerExceptions[0].Message}", $"ローカル履歴DB：{failure.InnerExceptions[1].Message}"],
            [$"Daily event log: {failure.InnerExceptions[0].Message}", $"Local history database: {failure.InnerExceptions[1].Message}"]);
    });

    public static void UnknownSinkName() => VerifyUnknownSinkNameAsync().GetAwaiter().GetResult();

    private static async Task VerifyUnknownSinkNameAsync()
    {
        var error = new IOException("Synthetic storage failure");
        var sink = new CompositeUpsEventSink(new DelegateSink((_, _) => Task.FromException(error)));
        var failure = await ExpectException<UpsEventSinkWriteException>(() => sink.WriteAsync(PowerLost, default));

        CheckLocalizedError(failure, [$"保存先：{error.Message}"], [$"Storage: {error.Message}"]);
    }

    private static void CheckLocalizedError(UpsEventSinkWriteException failure, string[] japaneseDetails, string[] englishDetails)
    {
        var originalLanguage = LocalizationManager.Language;
        try
        {
            LocalizationManager.Language = "ja-JP";
            var japanese = UiTextFormatting.EventStorageError(failure);
            Check(japanese == string.Join(Environment.NewLine, ["UPSイベントの保存エラー", ..japaneseDetails]),
                $"Unexpected Japanese error: {japanese}");
            LocalizationManager.Language = "en-US";
            var english = UiTextFormatting.EventStorageError(failure);
            Check(english == string.Join(Environment.NewLine, ["UPS event storage error", ..englishDetails]),
                $"Unexpected English error: {english}");
        }
        finally
        {
            LocalizationManager.Language = originalLanguage;
        }
    }

    public static void RequestedCancellation() => VerifyCancellationAsync().GetAwaiter().GetResult();

    private static async Task VerifyCancellationAsync()
    {
        using var cancellation = new CancellationTokenSource();
        var saved = new List<UpsEvent>();
        var cancelled = new OperationCanceledException(cancellation.Token);
        var cancelling = new DelegateSink((_, _) =>
        {
            cancellation.Cancel();
            throw cancelled;
        });
        var sink = new CompositeUpsEventSink(new RecordingEventSink(saved), cancelling, new RecordingEventSink(saved));

        var exception = await ExpectException<OperationCanceledException>(() => sink.WriteAsync(PowerLost, cancellation.Token));
        Check(ReferenceEquals(cancelled, exception), "Expected the original cancellation to propagate.");
        Check(saved.SequenceEqual([PowerLost]), "Expected the last sink to be skipped after cancellation.");
    }

    public static void UnexpectedCancellation() => VerifyUnexpectedCancellationAsync().GetAwaiter().GetResult();

    private static async Task VerifyUnexpectedCancellationAsync()
    {
        var saved = new List<UpsEvent>();
        var cancelled = new OperationCanceledException("Synthetic cancellation unrelated to polling");
        var cancelling = new DelegateSink((_, _) => Task.FromException(cancelled));
        var sink = new CompositeUpsEventSink(cancelling, new RecordingEventSink(saved));

        var exception = await ExpectException<UpsEventSinkWriteException>(() => sink.WriteAsync(PowerLost, default));
        Check(exception.InnerExceptions.SequenceEqual([cancelled]), "Expected the unexpected cancellation to be reported.");
        Check(saved.SequenceEqual([PowerLost]), "Expected the next sink to save the event.");
    }

    public static void ShutdownSuppressesSinkFailure() => VerifyShutdownSuppressesSinkFailureAsync().GetAwaiter().GetResult();

    private static async Task VerifyShutdownSuppressesSinkFailureAsync()
    {
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failing = new DelegateSink(async (_, token) =>
        {
            var stopRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => stopRequested.TrySetResult());
            writeStarted.TrySetResult();
            await stopRequested.Task;
            throw new IOException("Synthetic shutdown storage failure");
        });
        var sink = new CompositeUpsEventSink(failing);
        await using var engine = new UpsMonitorEngine(new TestAlertUpsProvider(), sink, 250, TimeSpan.FromMinutes(2));
        var errors = new List<Exception>();
        engine.MonitorError += errors.Add;

        engine.Start();
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Check(errors.Count == 0, $"Expected no monitor error during shutdown. Received {errors.Count}.");
    }

    private static async Task<TException> ExpectException<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException exception)
        {
            return exception;
        }

        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void InTemporaryDirectory(Func<AppPaths, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory("PowerGuardEventSinks-");
        try
        {
            test(new AppPaths(directory.FullName)).GetAwaiter().GetResult();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class DelegateSink(Func<UpsEvent, CancellationToken, Task> write) : IUpsEventSink
    {
        public Task WriteAsync(UpsEvent upsEvent, CancellationToken cancellationToken) => write(upsEvent, cancellationToken);
    }
}
