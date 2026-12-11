using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using UpsMonitor.Core;

[assembly: InternalsVisibleTo("UpsMonitor.Core.Tests")]

namespace UpsMonitor.Infrastructure;

public sealed partial class SqliteTelemetryStore : IUpsSnapshotSink, IUpsEventSink, IAsyncDisposable
{
    private static readonly TimeSpan HealthCheckpointInterval = TimeSpan.FromHours(24);
    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly TimeSpan _rawRetention;
    private readonly TimeSpan _rawUsageCheckpoint;
    private readonly string _readConnectionString;
    private readonly Dictionary<(string DeviceId, TelemetryMetric Metric), RollupAccumulator> _activeRollups = [];
    private readonly Dictionary<string, RawValueCheckpoint> _rawValueCheckpoints = [];
    private readonly Dictionary<string, BatteryHealthObservation> _healthCheckpoints = [];
    private readonly Dictionary<string, UpsPowerState> _lastStates = [];
    private long _currentRollupBucket = -1;
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public SqliteTelemetryStore(AppPaths paths, HistoryConfiguration configuration)
        : this(paths, configuration, TimeProvider.System, HistoryQueueLimits.Default)
    {
    }

    internal SqliteTelemetryStore(
        AppPaths paths, HistoryConfiguration configuration, TimeProvider clock, HistoryQueueLimits limits,
        TimeProvider? retryClock = null)
    {
        _databasePath = paths.TelemetryDatabaseFile;
        _rawRetention = TimeSpan.FromDays(configuration.RawRetentionDays);
        _rawUsageCheckpoint = TimeSpan.FromSeconds(configuration.RawUsageCheckpointSeconds);
        _clock = clock;
        _retryClock = retryClock ?? clock;
        _limits = limits;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 1,
        };
        _connectionString = builder.ToString();
        builder.Mode = SqliteOpenMode.ReadOnly;
        builder.Pooling = true;
        _readConnectionString = builder.ToString();
    }

    public string DatabasePath => _databasePath;
    internal string ConnectionString => _connectionString;

    private void WriteRequest(SqliteConnection connection, HistoryWriteRequest request)
    {
        switch (request)
        {
            case SnapshotWriteRequest snapshot:
                WriteSnapshot(connection, snapshot.Snapshot, snapshot.DeviceId);
                break;
            case EventWriteRequest upsEvent:
                RunTransaction(connection, transaction => WriteEvent(connection, transaction, upsEvent));
                break;
            case HealthWriteRequest health:
                WriteHealth(connection, health.Observation);
                break;
        }
    }

    private void WriteSnapshot(SqliteConnection connection, UpsSnapshot snapshot, string deviceId)
    {
        var timestampMilliseconds = snapshot.Timestamp.ToUniversalTime().ToUnixTimeMilliseconds();
        var state = UpsPowerStateEvaluator.Evaluate(snapshot);
        var telemetry = UpsTelemetryValidator.Normalize(snapshot);
        var values = MetricValues(snapshot, telemetry);
        var bucket = timestampMilliseconds - (timestampMilliseconds % 60_000);
        var saveClosingBucket = _activeRollups.Count != 0 && bucket != _currentRollupBucket;
        var stateChanged = !_lastStates.TryGetValue(deviceId, out var previousState) || previousState != state;
        var rawUpdates = new Dictionary<string, RawValueCheckpoint>();
        var rollupRequestFailed = false;

        void SaveSnapshot(SqliteTransaction transaction)
        {
            rawUpdates.Clear();
            InsertSnapshot(connection, transaction, deviceId, timestampMilliseconds, snapshot, telemetry, state);
            if (saveClosingBucket)
            {
                try
                {
                    SaveRollups(connection, transaction);
                }
                catch (SqliteException error) when (ClassifyFailure(error, request: true).Kind == RetryKind.Request)
                {
                    rollupRequestFailed = true;
                    throw;
                }
            }

            if (stateChanged)
                InsertStateChange(connection, transaction, deviceId, timestampMilliseconds, state);

            foreach (var item in snapshot.Telemetry)
            {
                if (!item.HasValue || item.NumericValue is not { } value || !double.IsFinite(value))
                    continue;

                var key = $"{deviceId}:{item.Key}";
                var previous = rawUpdates.GetValueOrDefault(key) ?? _rawValueCheckpoints.GetValueOrDefault(key);
                if (previous is not null && previous.NumericValue == value && previous.RawValue == item.RawValue &&
                    snapshot.Timestamp - previous.Timestamp < _rawUsageCheckpoint)
                    continue;

                InsertRawValue(connection, transaction, deviceId, timestampMilliseconds, item, value);
                rawUpdates[key] = new(value, item.RawValue, snapshot.Timestamp);
            }
        }

        try
        {
            RunTransaction(connection, SaveSnapshot);
        }
        catch (WriteFailure failure) when (rollupRequestFailed)
        {
            // A rejected minute must not block future samples at the boundary.
            DiscardRollups();
            if (!failure.RetrySafe)
                throw;

            saveClosingBucket = false;
            RunTransaction(connection, SaveSnapshot);
        }
        catch (WriteFailure failure) when (saveClosingBucket && failure.MayHaveCommitted)
        {
            // The additive rollups may already have committed.
            DiscardRollups();
            throw;
        }

        if (saveClosingBucket)
            ClearRollups();
        _currentRollupBucket = bucket;
        foreach (var (metric, value) in values)
        {
            if (value is not { } numericValue)
                continue;

            var key = (deviceId, metric);
            if (_activeRollups.TryGetValue(key, out var accumulator))
                accumulator.Add(numericValue, timestampMilliseconds);
            else
                _activeRollups[key] = new RollupAccumulator(deviceId, bucket, metric, numericValue, timestampMilliseconds);
        }
        _pendingRollups = _activeRollups.Count;

        if (stateChanged)
            _lastStates[deviceId] = state;
        foreach (var (key, checkpoint) in rawUpdates)
            _rawValueCheckpoints[key] = checkpoint;
    }

    private void RunTransaction(SqliteConnection connection, Action<SqliteTransaction> write)
    {
        CheckWriteDeadline();
        SqliteTransaction transaction;
        try
        {
            transaction = connection.BeginTransaction();
        }
        catch (Exception error)
        {
            // The request has issued no SQL.
            throw new WriteFailure(error, retrySafe: true, mayHaveCommitted: false);
        }

        var committing = false;
        try
        {
            write(transaction);
            CheckWriteDeadline();
            committing = true;
            transaction.Commit();
        }
        catch (Exception error)
        {
            var rolledBack = false;
            try
            {
                transaction.Rollback();
                rolledBack = true;
                transaction.Dispose();
            }
            catch (Exception rollbackError) when (rollbackError is SqliteException or InvalidOperationException)
            {
                // The worker closes the connection when rollback cannot be confirmed.
                // Preserve the original error for classification.
            }

            throw new WriteFailure(error, rolledBack, committing && !rolledBack);
        }

        transaction.Dispose();
    }

    private void InsertSnapshot(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string deviceId,
        long timestampMilliseconds,
        UpsSnapshot snapshot,
        UpsTelemetry telemetry,
        UpsPowerState state)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR REPLACE INTO telemetry_samples (
                device_id, timestamp_utc_ms, is_connected, power_state,
                input_voltage, output_voltage, battery_voltage, battery_percent,
                runtime_seconds, load_percent, active_power_watts, apparent_power_va,
                frequency_hz, temperature_c, ac_present, charging, discharging,
                low_battery, shutdown_imminent, overload, boost)
            VALUES (
                $device, $timestamp, $connected, $state,
                $inputVoltage, $outputVoltage, $batteryVoltage, $batteryPercent,
                $runtime, $load, $activePower, $apparentPower,
                $frequency, $temperature, $acPresent, $charging, $discharging,
                $lowBattery, $shutdownImminent, $overload, $boost);
            """;
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$timestamp", timestampMilliseconds);
        command.Parameters.AddWithValue("$connected", snapshot.IsConnected ? 1 : 0);
        command.Parameters.AddWithValue("$state", (int)state);
        AddNullable(command, "$inputVoltage", ValidNumber(snapshot.InputVoltage, 0, 1_000));
        AddNullable(command, "$outputVoltage", ValidNumber(snapshot.OutputVoltage, 0, 1_000));
        AddNullable(command, "$batteryVoltage", Validated(telemetry.BatteryVoltage));
        AddNullable(command, "$batteryPercent", Validated(telemetry.BatteryChargePercent));
        AddNullable(command, "$runtime", telemetry.RuntimeRemaining.IsValid
            ? telemetry.RuntimeRemaining.Value?.TotalSeconds
            : null);
        AddNullable(command, "$load", Validated(telemetry.LoadPercent));
        AddNullable(command, "$activePower", Validated(telemetry.ActivePowerWatts));
        AddNullable(command, "$apparentPower", ValidNumber(snapshot.ApparentPower, 0, 1_000_000));
        AddNullable(command, "$frequency", ValidNumber(snapshot.Frequency, 0, 1_000));
        AddNullable(command, "$temperature", ValidNumber(snapshot.Temperature, -100, 300));
        AddNullable(command, "$acPresent", BooleanValue(snapshot.AcPresent));
        AddNullable(command, "$charging", BooleanValue(snapshot.Charging));
        AddNullable(command, "$discharging", BooleanValue(snapshot.Discharging));
        AddNullable(command, "$lowBattery", BooleanValue(snapshot.LowBattery));
        AddNullable(command, "$shutdownImminent", BooleanValue(snapshot.ShutdownImminent));
        AddNullable(command, "$overload", BooleanValue(snapshot.Overload));
        AddNullable(command, "$boost", BooleanValue(snapshot.Boost));
        ExecuteWrite(command);
    }

    private void FlushActiveRollups(SqliteConnection connection)
    {
        if (_activeRollups.Count == 0)
            return;

        try
        {
            RunTransaction(connection, transaction => SaveRollups(connection, transaction));
        }
        catch (WriteFailure failure)
        {
            SetRollupWritePending(true);
            if (failure.MayHaveCommitted)
                DiscardRollups();
            throw;
        }
        ClearRollups();
    }

    private void ClearRollups()
    {
        DiscardRollups();
        SetRollupWritePending(false);
    }

    private void DiscardRollups()
    {
        _activeRollups.Clear();
        _pendingRollups = 0;
    }

    private void SaveRollups(SqliteConnection connection, SqliteTransaction transaction)
    {
        foreach (var acc in _activeRollups.Values)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO telemetry_rollups_1m (
                    device_id, bucket_utc_ms, metric, minimum, maximum, value_sum,
                    sample_count, last_value, last_timestamp_utc_ms)
                VALUES ($device, $bucket, $metric, $min, $max, $sum, $count, $lastVal, $lastTime)
                ON CONFLICT(device_id, bucket_utc_ms, metric) DO UPDATE SET
                    minimum = MIN(minimum, excluded.minimum),
                    maximum = MAX(maximum, excluded.maximum),
                    value_sum = value_sum + excluded.value_sum,
                    sample_count = sample_count + excluded.sample_count,
                    last_value = excluded.last_value,
                    last_timestamp_utc_ms = excluded.last_timestamp_utc_ms;
                """;
            command.Parameters.AddWithValue("$device", acc.DeviceId);
            command.Parameters.AddWithValue("$bucket", acc.BucketUtcMs);
            command.Parameters.AddWithValue("$metric", (int)acc.Metric);
            command.Parameters.AddWithValue("$min", acc.Minimum);
            command.Parameters.AddWithValue("$max", acc.Maximum);
            command.Parameters.AddWithValue("$sum", acc.ValueSum);
            command.Parameters.AddWithValue("$count", acc.SampleCount);
            command.Parameters.AddWithValue("$lastVal", acc.LastValue);
            command.Parameters.AddWithValue("$lastTime", acc.LastTimestampUtcMs);
            try
            {
                ExecuteWrite(command);
            }
            catch (SqliteException)
            {
                SetRollupWritePending(true);
                throw;
            }
        }
    }

    private void InsertStateChange(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string deviceId,
        long timestampMilliseconds,
        UpsPowerState state)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ups_state_changes (device_id, timestamp_utc_ms, power_state)
            VALUES ($device, $timestamp, $state);
            """;
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$timestamp", timestampMilliseconds);
        command.Parameters.AddWithValue("$state", (int)state);
        ExecuteWrite(command);
    }

    private void InsertRawValue(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string deviceId,
        long timestampMilliseconds,
        UpsTelemetryItem item,
        double value)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO raw_telemetry_values (
                device_id, timestamp_utc_ms, metric_key, usage_page, usage,
                report_type, report_id, numeric_value, raw_value, unit_symbol,
                usage_name, collection_path, is_vendor_defined)
            VALUES (
                $device, $timestamp, $key, $page, $usage,
                $reportType, $reportId, $value, $raw, $unit,
                $name, $collection, $vendorDefined);
            """;
        command.Parameters.AddWithValue("$device", deviceId);
        command.Parameters.AddWithValue("$timestamp", timestampMilliseconds);
        command.Parameters.AddWithValue("$key", item.Key);
        command.Parameters.AddWithValue("$page", item.UsagePage);
        command.Parameters.AddWithValue("$usage", item.Usage);
        command.Parameters.AddWithValue("$reportType", item.ReportType);
        command.Parameters.AddWithValue("$reportId", item.ReportId);
        command.Parameters.AddWithValue("$value", value);
        AddNullable(command, "$raw", item.RawValue);
        AddNullable(command, "$unit", item.UnitSymbol);
        command.Parameters.AddWithValue("$name", item.UsageName);
        command.Parameters.AddWithValue("$collection", item.CollectionPath);
        command.Parameters.AddWithValue("$vendorDefined", item.IsVendorDefined ? 1 : 0);
        ExecuteWrite(command);
    }

    private void WriteEvent(SqliteConnection connection, SqliteTransaction transaction, EventWriteRequest request)
    {
        var upsEvent = request.Event;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO ups_events (
                device_id, timestamp_utc_ms, event_type, message, previous_state, current_state)
            VALUES ($device, $timestamp, $type, $message, $previous, $current);
            """;
        command.Parameters.AddWithValue("$device", request.DeviceId);
        command.Parameters.AddWithValue("$timestamp", upsEvent.Timestamp.ToUniversalTime().ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$type", (int)upsEvent.Type);
        command.Parameters.AddWithValue("$message", upsEvent.Message);
        command.Parameters.AddWithValue("$previous", (int)upsEvent.PreviousState);
        command.Parameters.AddWithValue("$current", (int)upsEvent.CurrentState);
        ExecuteWrite(command);
    }

    private void WriteHealth(SqliteConnection connection, BatteryHealthObservation observation)
    {
        var shouldWrite = !_healthCheckpoints.TryGetValue(observation.DeviceId, out var previous)
            || !HealthEquivalent(previous, observation)
            || observation.Timestamp - previous.Timestamp >= HealthCheckpointInterval;
        if (!shouldWrite)
        {
            return;
        }

        RunTransaction(connection, transaction =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO battery_health_observations (
                    device_id, timestamp_utc_ms, health_percent, relative_performance_percent,
                    status, method, confidence, anchor_source, vendor_category, replacement_status)
                VALUES (
                    $device, $timestamp, $health, $relative,
                    $status, $method, $confidence, $source, $category, $replacement);
                """;
            command.Parameters.AddWithValue("$device", observation.DeviceId);
            command.Parameters.AddWithValue("$timestamp", observation.Timestamp.ToUniversalTime().ToUnixTimeMilliseconds());
            AddNullable(command, "$health", observation.HealthPercent);
            AddNullable(command, "$relative", observation.RelativePerformancePercent);
            command.Parameters.AddWithValue("$status", (int)observation.Status);
            command.Parameters.AddWithValue("$method", (int)observation.Method);
            command.Parameters.AddWithValue("$confidence", (int)observation.Confidence);
            AddNullable(command, "$source", observation.AnchorSource);
            command.Parameters.AddWithValue("$category", (int)observation.VendorCategory);
            command.Parameters.AddWithValue("$replacement", (int)observation.ReplacementStatus);
            ExecuteWrite(command);
        });
        _healthCheckpoints[observation.DeviceId] = observation;
    }

    private void MaybeCleanup(SqliteConnection connection, DateTimeOffset now)
    {
        if (ShutdownExpired || now - _lastCleanup < TimeSpan.FromHours(1))
            return;

        // A retention failure never retries the already committed request.
        var cutoff = (now - _rawRetention).ToUniversalTime().ToUnixTimeMilliseconds();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM telemetry_samples WHERE timestamp_utc_ms < $cutoff;
            DELETE FROM raw_telemetry_values WHERE timestamp_utc_ms < $cutoff;
            PRAGMA wal_checkpoint(PASSIVE);
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        ExecuteWrite(command);
        _lastCleanup = now;
    }

    private static IReadOnlyDictionary<TelemetryMetric, double?> MetricValues(
        UpsSnapshot snapshot,
        UpsTelemetry telemetry) => new Dictionary<TelemetryMetric, double?>
        {
            [TelemetryMetric.InputVoltage] = ValidNumber(snapshot.InputVoltage, 0, 1_000),
            [TelemetryMetric.OutputVoltage] = ValidNumber(snapshot.OutputVoltage, 0, 1_000),
            [TelemetryMetric.BatteryVoltage] = Validated(telemetry.BatteryVoltage),
            [TelemetryMetric.BatteryPercent] = Validated(telemetry.BatteryChargePercent),
            [TelemetryMetric.RuntimeMinutes] = telemetry.RuntimeRemaining.IsValid
                ? telemetry.RuntimeRemaining.Value?.TotalMinutes
                : null,
            [TelemetryMetric.LoadPercent] = Validated(telemetry.LoadPercent),
            [TelemetryMetric.ActivePowerWatts] = Validated(telemetry.ActivePowerWatts),
            [TelemetryMetric.ApparentPowerVoltAmperes] = ValidNumber(snapshot.ApparentPower, 0, 1_000_000),
            [TelemetryMetric.FrequencyHertz] = ValidNumber(snapshot.Frequency, 0, 1_000),
            [TelemetryMetric.TemperatureCelsius] = ValidNumber(snapshot.Temperature, -100, 300),
        };

    private static bool HealthEquivalent(BatteryHealthObservation left, BatteryHealthObservation right) =>
        left.HealthPercent == right.HealthPercent
        && left.RelativePerformancePercent == right.RelativePerformancePercent
        && left.Status == right.Status
        && left.Method == right.Method
        && left.Confidence == right.Confidence
        && left.AnchorSource == right.AnchorSource
        && left.VendorCategory == right.VendorCategory
        && left.ReplacementStatus == right.ReplacementStatus;

    private static double? Validated(ValidatedTelemetryValue<double> value) =>
        value.IsValid ? value.Value : null;

    private static double? ValidNumber(double? value, double minimum, double maximum) =>
        value is { } number && double.IsFinite(number) && number >= minimum && number <= maximum
            ? number
            : null;

    private static int? BooleanValue(bool? value) => value switch
    {
        true => 1,
        false => 0,
        _ => null,
    };

    private static void AddNullable(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private void ExecuteWrite(SqliteCommand command)
    {
        CheckWriteDeadline();
        command.ExecuteNonQuery();
    }

    private void ExecuteSchema(SqliteConnection connection)
    {
        CheckSchemaVersion(ReadSchemaVersion(connection));
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout=200; PRAGMA journal_mode=WAL;";
            ExecuteWrite(pragma);
            pragma.CommandText = """
                PRAGMA synchronous=NORMAL;
                PRAGMA foreign_keys=ON;
                PRAGMA cache_size=-20000;
                PRAGMA mmap_size=268435456;
                PRAGMA temp_store=MEMORY;
                """;
            ExecuteWrite(pragma);
        }

        CheckWriteDeadline();
        using var transaction = connection.BeginTransaction();
        var version = ReadSchemaVersion(connection, transaction);
        CheckSchemaVersion(version);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (version == 0)
            CreateSchema(command);
        else if (version == 1)
        {
            command.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_telemetry_samples_time
                    ON telemetry_samples(timestamp_utc_ms);
                CREATE INDEX IF NOT EXISTS ix_raw_values_time
                    ON raw_telemetry_values(timestamp_utc_ms);
                PRAGMA user_version=2;
                """;
            ExecuteWrite(command);
        }

        command.CommandText = """
            SELECT * FROM telemetry_samples LIMIT 0;
            SELECT * FROM raw_telemetry_values LIMIT 0;
            SELECT * FROM telemetry_rollups_1m LIMIT 0;
            SELECT * FROM ups_events LIMIT 0;
            SELECT * FROM ups_state_changes LIMIT 0;
            SELECT * FROM battery_health_observations LIMIT 0;
            """;
        ExecuteWrite(command);
        CheckWriteDeadline();
        transaction.Commit();
    }

    private long ReadSchemaVersion(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        CheckWriteDeadline();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void CheckSchemaVersion(long version)
    {
        if (version is < 0 or > 2)
            throw new UnsupportedHistorySchema(version);
    }

    private void CreateSchema(SqliteCommand command)
    {
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS telemetry_samples (
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                timestamp_utc_ms INTEGER NOT NULL,
                is_connected INTEGER NOT NULL,
                power_state INTEGER NOT NULL,
                input_voltage REAL,
                output_voltage REAL,
                battery_voltage REAL,
                battery_percent REAL,
                runtime_seconds REAL,
                load_percent REAL,
                active_power_watts REAL,
                apparent_power_va REAL,
                frequency_hz REAL,
                temperature_c REAL,
                ac_present INTEGER,
                charging INTEGER,
                discharging INTEGER,
                low_battery INTEGER,
                shutdown_imminent INTEGER,
                overload INTEGER,
                boost INTEGER,
                UNIQUE(device_id, timestamp_utc_ms)
            );
            CREATE INDEX IF NOT EXISTS ix_telemetry_samples_device_time
                ON telemetry_samples(device_id, timestamp_utc_ms);
            CREATE INDEX IF NOT EXISTS ix_telemetry_samples_time
                ON telemetry_samples(timestamp_utc_ms);

            CREATE TABLE IF NOT EXISTS telemetry_rollups_1m (
                device_id TEXT NOT NULL,
                bucket_utc_ms INTEGER NOT NULL,
                metric INTEGER NOT NULL,
                minimum REAL NOT NULL,
                maximum REAL NOT NULL,
                value_sum REAL NOT NULL,
                sample_count INTEGER NOT NULL,
                last_value REAL NOT NULL,
                last_timestamp_utc_ms INTEGER NOT NULL,
                PRIMARY KEY(device_id, bucket_utc_ms, metric)
            );
            CREATE INDEX IF NOT EXISTS ix_rollups_device_metric_time
                ON telemetry_rollups_1m(device_id, metric, bucket_utc_ms);

            CREATE TABLE IF NOT EXISTS raw_telemetry_values (
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                timestamp_utc_ms INTEGER NOT NULL,
                metric_key TEXT NOT NULL,
                usage_page INTEGER NOT NULL,
                usage INTEGER NOT NULL,
                report_type TEXT NOT NULL,
                report_id INTEGER NOT NULL,
                numeric_value REAL NOT NULL,
                raw_value INTEGER,
                unit_symbol TEXT,
                usage_name TEXT NOT NULL,
                collection_path TEXT NOT NULL,
                is_vendor_defined INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_raw_values_device_metric_time
                ON raw_telemetry_values(device_id, metric_key, timestamp_utc_ms);
            CREATE INDEX IF NOT EXISTS ix_raw_values_time
                ON raw_telemetry_values(timestamp_utc_ms);

            CREATE TABLE IF NOT EXISTS ups_events (
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                timestamp_utc_ms INTEGER NOT NULL,
                event_type INTEGER NOT NULL,
                message TEXT NOT NULL,
                previous_state INTEGER NOT NULL,
                current_state INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_events_device_time
                ON ups_events(device_id, timestamp_utc_ms);

            CREATE TABLE IF NOT EXISTS ups_state_changes (
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                timestamp_utc_ms INTEGER NOT NULL,
                power_state INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_state_changes_device_time
                ON ups_state_changes(device_id, timestamp_utc_ms);

            CREATE TABLE IF NOT EXISTS battery_health_observations (
                id INTEGER PRIMARY KEY,
                device_id TEXT NOT NULL,
                timestamp_utc_ms INTEGER NOT NULL,
                health_percent REAL,
                relative_performance_percent REAL,
                status INTEGER NOT NULL,
                method INTEGER NOT NULL,
                confidence INTEGER NOT NULL,
                anchor_source TEXT,
                vendor_category INTEGER NOT NULL,
                replacement_status INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_health_device_time
                ON battery_health_observations(device_id, timestamp_utc_ms);

            PRAGMA user_version=2;
            """;
        ExecuteWrite(command);
    }

    private sealed record RawValueCheckpoint(
        double NumericValue,
        long? RawValue,
        DateTimeOffset Timestamp);

    private sealed class RollupAccumulator(
        string deviceId,
        long bucketUtcMs,
        TelemetryMetric metric,
        double initialValue,
        long initialTimestampUtcMs)
    {
        public string DeviceId { get; } = deviceId;
        public long BucketUtcMs { get; } = bucketUtcMs;
        public TelemetryMetric Metric { get; } = metric;
        public double Minimum { get; private set; } = initialValue;
        public double Maximum { get; private set; } = initialValue;
        public double ValueSum { get; private set; } = initialValue;
        public int SampleCount { get; private set; } = 1;
        public double LastValue { get; private set; } = initialValue;
        public long LastTimestampUtcMs { get; private set; } = initialTimestampUtcMs;

        public void Add(double value, long timestampUtcMs)
        {
            if (value < Minimum) Minimum = value;
            if (value > Maximum) Maximum = value;
            ValueSum += value;
            SampleCount++;
            LastValue = value;
            LastTimestampUtcMs = timestampUtcMs;
        }
    }
}
