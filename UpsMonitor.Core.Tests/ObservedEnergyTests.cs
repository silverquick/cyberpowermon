using Microsoft.Data.Sqlite;
using UpsMonitor.Core;
using UpsMonitor.Infrastructure;
using static HistoryViewModelTests;

/// <summary>
/// 履歴の電力量は「観測のあった 1 分」だけを積算し、日次・月次レポートと一致する（候補 #6）。
/// 合成データ（一時ディレクトリの SQLite）だけを使う。
/// </summary>
internal static class ObservedEnergyTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly string DeviceId = UpsDeviceIdentity.Create(Device);
    private static readonly TelemetryMetric[] AllMetrics = Enum.GetValues<TelemetryMetric>();
    private const double KwhPerWattMinute = 1.0 / 60_000.0;

    private static void Near(double expected, double? actual, double tolerance) =>
        Check(actual is { } value && Math.Abs(expected - value) <= tolerance, $"expected {expected}, got {actual?.ToString() ?? "null"}");

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"expected {expected}, got {actual}");

    private static UpsSnapshot Sample(DateTimeOffset time, double? watts) => new()
    {
        Device = Device, Timestamp = time, IsConnected = true, AcPresent = true,
        InputVoltage = 100, ActivePower = watts, ApparentPower = 100, PercentLoad = 10, BatteryPercent = 90,
    };

    private static async Task Write(SqliteTelemetryStore store, DateTimeOffset time, double? watts) =>
        await store.WriteAsync(Sample(time, watts), default);

    private static async Task<double> ReportTotal(SqliteTelemetryStore store, DateTimeOffset from, DateTimeOffset to, EnergyReportPeriod period, string? deviceId = null) =>
        (await store.QueryEnergyReportsAsync(deviceId ?? DeviceId, from, to, period, 30)).Sum(item => item.EnergyKwh);

    /// <summary>要約・累積グラフ・日次・月次レポートの合計が同じ値になることを確かめる。</summary>
    private static async Task AssertConsistent(SqliteTelemetryStore store, DateTimeOffset from, DateTimeOffset to, double expectedKwh, string label)
    {
        var result = await store.QueryHistoryAsync(DeviceId, from, to, AllMetrics);
        Near(expectedKwh, result.Summary!.TotalEnergyKwh, 1e-9);
        Near(expectedKwh, result.CumulativeEnergyKwh[^1].Average, 1e-9);
        Near(expectedKwh, await ReportTotal(store, from, to, EnergyReportPeriod.Day), 1e-9);
        Near(expectedKwh, await ReportTotal(store, from, to, EnergyReportPeriod.Month), 1e-9);
        foreach (var point in result.CumulativeEnergyKwh)
        {
            Check(point.Timestamp >= from && point.Timestamp <= to, $"{label}: cumulative point {point.Timestamp:O} is inside [{from:O}, {to:O}]");
        }

        for (var i = 1; i < result.CumulativeEnergyKwh.Count; i++)
        {
            Check(result.CumulativeEnergyKwh[i].Average >= result.CumulativeEnergyKwh[i - 1].Average, $"{label}: cumulative is monotonic");
            Check(result.CumulativeEnergyKwh[i].Timestamp > result.CumulativeEnergyKwh[i - 1].Timestamp, $"{label}: cumulative timestamps ascend");
        }
    }

    private static double Minutes(params double[] watts) => watts.Sum() * KwhPerWattMinute;

    private static async Task<double?> HistoryTotal(SqliteTelemetryStore store, string deviceId, DateTimeOffset from, DateTimeOffset to) =>
        (await store.QueryHistoryAsync(deviceId, from, to, AllMetrics)).Summary!.TotalEnergyKwh;

    public static void SparseObservationsAreNotStretchedOverTheRange() => WithStore(async store =>
    {
        // 60 W の観測が 6 時間離れた 1 分ずつ 2 回だけ。選んだ範囲 23 時間 × 60 W = 1.38 kWh にはならない。
        var first = Anchor.AddHours(-22);
        await Write(store, first, 60);
        await Write(store, first.AddHours(6), 60);
        await store.FlushAsync();

        var from = Anchor.AddHours(-23);
        var result = await store.QueryHistoryAsync(DeviceId, from, Anchor, AllMetrics);
        Near(2 * 60 * KwhPerWattMinute, result.Summary!.TotalEnergyKwh, 1e-9);
        Check(Math.Abs(result.Summary.TotalEnergyKwh!.Value - 1.38) > 1.0, "not average times whole range");
        Equal(2, result.CumulativeEnergyKwh.Count);
        await AssertConsistent(store, from, Anchor, 2 * 60 * KwhPerWattMinute, "sparse raw range");
        // 24 時間を超えるロールアップ経路でも同じ値になる。
        await AssertConsistent(store, Anchor.AddHours(-25), Anchor, 2 * 60 * KwhPerWattMinute, "sparse rollup range");
        await AssertConsistent(store, Anchor.AddDays(-30), Anchor, 2 * 60 * KwhPerWattMinute, "sparse 30 days");
    }).GetAwaiter().GetResult();

    public static void NoObservationZeroWattAndSinglePoint() => WithStore(async store =>
    {
        // 電圧だけの観測（有効電力なし）→ 電力量は null、累積グラフは空。
        await Write(store, Anchor.AddMinutes(-30), null);
        await store.FlushAsync();
        var from = Anchor.AddHours(-1);
        var noPower = await store.QueryHistoryAsync(DeviceId, from, Anchor, AllMetrics);
        Check(noPower.Summary!.TotalEnergyKwh is null && noPower.CumulativeEnergyKwh.Count == 0, "no active power observed");
        // 観測がまったく無い範囲も同じ。
        var empty = await store.QueryHistoryAsync(DeviceId, Anchor.AddDays(-10), Anchor.AddDays(-9), AllMetrics);
        Check(empty.Summary!.TotalEnergyKwh is null && empty.CumulativeEnergyKwh.Count == 0, "nothing observed");
        // 有効電力を問い合わせないときは積算しない。
        await Write(store, Anchor.AddMinutes(-20), 120);
        await store.FlushAsync();
        var voltageOnly = await store.QueryHistoryAsync(DeviceId, from, Anchor, [TelemetryMetric.InputVoltage]);
        Check(voltageOnly.Summary!.TotalEnergyKwh is null && voltageOnly.CumulativeEnergyKwh.Count == 0, "active power not requested");

        // 観測 1 点だけ → その 1 分の電力量。
        var single = await store.QueryHistoryAsync(DeviceId, from, Anchor, AllMetrics);
        Near(120 * KwhPerWattMinute, single.Summary!.TotalEnergyKwh, 1e-9);
        Equal(1, single.CumulativeEnergyKwh.Count);
        await AssertConsistent(store, from, Anchor, 120 * KwhPerWattMinute, "single observation");

        // 0 W の観測 → 0 kWh（null ではない）。
        await Write(store, Anchor.AddMinutes(-10), 0);
        await store.FlushAsync();
        var zero = await store.QueryHistoryAsync(DeviceId, Anchor.AddMinutes(-15), Anchor, AllMetrics);
        Check(zero.Summary!.TotalEnergyKwh is { } kwh && kwh == 0.0, "zero watt observation is 0 kWh");
        Equal(1, zero.CumulativeEnergyKwh.Count);
        Near(0.0, zero.CumulativeEnergyKwh[0].Average, 1e-12);
    }).GetAwaiter().GetResult();

    public static void RawRetentionBoundaryAndDownsampling() => WithStore(async store =>
    {
        // 古い 3 分 (120 W) と最近の 2 分 (60 W)。raw の保持期間（既定 14 日）を過ぎた古い raw は消えるが、ロールアップは残る。
        var old = Anchor.AddDays(-20);
        for (var minute = 0; minute < 3; minute++)
        {
            await Write(store, old.AddMinutes(minute), 120);
        }

        for (var minute = 0; minute < 2; minute++)
        {
            await Write(store, Anchor.AddHours(-2).AddMinutes(minute), 60);
        }

        await store.FlushAsync();
        var statistics = await store.GetStatisticsAsync();
        Equal(2L, statistics.SampleCount); // 古い raw は掃除済み

        var oldEnergy = 3 * 120 * KwhPerWattMinute;
        var recentEnergy = 2 * 60 * KwhPerWattMinute;
        await AssertConsistent(store, Anchor.AddHours(-12), Anchor, recentEnergy, "raw range");
        await AssertConsistent(store, Anchor.AddDays(-30), Anchor, oldEnergy + recentEnergy, "rollup range spanning raw boundary");
        await AssertConsistent(store, old.AddMinutes(-1), old.AddMinutes(10), oldEnergy, "pruned raw range");

        // 間引きは積算の後: 点数を最小にしても合計は変わらず、点は累積のまま単調に増える。
        var coarse = await store.QueryHistoryAsync(DeviceId, Anchor.AddDays(-30), Anchor, AllMetrics, maximumPoints: 60);
        Near(oldEnergy + recentEnergy, coarse.Summary!.TotalEnergyKwh, 1e-9);
        Near(oldEnergy + recentEnergy, coarse.CumulativeEnergyKwh[^1].Average, 1e-9);
        Equal(2, coarse.CumulativeEnergyKwh.Count);
        Near(oldEnergy, coarse.CumulativeEnergyKwh[0].Average, 1e-9);
    }).GetAwaiter().GetResult();

    public static void MinuteBucketsAreHalfOpenAtBothEnds() => WithStore(async store =>
    {
        // 5 分連続（60, 120, 180, 240, 300 W）。範囲 [from, to) は 1 分バケットの [floor(from), floor(to)) として数える。
        var watts = new double[] { 60, 120, 180, 240, 300 };
        for (var minute = 0; minute < watts.Length; minute++)
        {
            await Write(store, Anchor.AddMinutes(minute), watts[minute]);
        }

        await store.FlushAsync();
        var m = Anchor;

        // 端が分の区切りに一致する。
        Near(Minutes(60, 120, 180, 240, 300), await HistoryTotal(store, DeviceId, m, m.AddMinutes(5)), 1e-9);
        Near(Minutes(180, 240), await HistoryTotal(store, DeviceId, m.AddMinutes(2), m.AddMinutes(4)), 1e-9);
        // 端が分の途中: from を含む分は数え、to を含む分は数えない（12:00:30〜12:03:30 は 12:00, 12:01, 12:02）。
        Near(Minutes(60, 120, 180), await HistoryTotal(store, DeviceId, m.AddSeconds(30), m.AddMinutes(3).AddSeconds(30)), 1e-9);
        // レビュー指摘の例: 12:00:20〜12:01:05 は 12:00 の分だけ。範囲外の 12:01 の分（120 W）は数えない。
        Near(Minutes(60), await HistoryTotal(store, DeviceId, m.AddSeconds(20), m.AddMinutes(1).AddSeconds(5)), 1e-9);
        // 1 分の中だけの範囲は、数える分が無い（観測なしと同じ扱い）。
        var inside = await store.QueryHistoryAsync(DeviceId, m.AddSeconds(10), m.AddSeconds(50), AllMetrics);
        Check(inside.Summary!.TotalEnergyKwh is null && inside.CumulativeEnergyKwh.Count == 0, "range inside one minute counts no minute");

        // 隣り合う範囲 [A, B) と [B, C) の合計が [A, C) と一致する（端の分を二重に数えない）。履歴の要約も日次・月次レポートも。
        foreach (var (a, b, c) in new[]
        {
            (m, m.AddMinutes(2), m.AddMinutes(5)),
            (m.AddSeconds(10), m.AddMinutes(2).AddSeconds(25), m.AddMinutes(5)),
            (m.AddSeconds(10), m.AddMinutes(3), m.AddMinutes(4).AddSeconds(45)),
        })
        {
            var left = await store.QueryHistoryAsync(DeviceId, a, b, AllMetrics);
            var right = await store.QueryHistoryAsync(DeviceId, b, c, AllMetrics);
            var whole = await store.QueryHistoryAsync(DeviceId, a, c, AllMetrics);
            Near(whole.Summary!.TotalEnergyKwh.GetValueOrDefault(),
                left.Summary!.TotalEnergyKwh.GetValueOrDefault() + right.Summary!.TotalEnergyKwh.GetValueOrDefault(), 1e-12);
            foreach (var period in new[] { EnergyReportPeriod.Day, EnergyReportPeriod.Month })
            {
                Near(await ReportTotal(store, a, c, period), await ReportTotal(store, a, b, period) + await ReportTotal(store, b, c, period), 1e-12);
                Near(whole.Summary.TotalEnergyKwh.GetValueOrDefault(), await ReportTotal(store, a, c, period), 1e-12);
            }
        }
    }).GetAwaiter().GetResult();

    public static void CumulativePointsStayInsideTheRange() => WithStore(async store =>
    {
        // レビュー指摘の再現: 7 日表示（15 分バケット）で from が分の途中。最初に観測した分がバケットの先頭へ戻り、
        // from より前に描かれていた。点の時刻は、そのバケットで最後に積算した分（先頭の分だけなら from）にする。
        var week = Anchor.AddDays(-7);
        for (var minute = 0; minute <= 40; minute++)
        {
            await Write(store, week.AddMinutes(minute), 60);
        }

        await store.FlushAsync();
        var from = week.AddSeconds(20);
        var result = await store.QueryHistoryAsync(DeviceId, from, Anchor, AllMetrics);
        await AssertConsistent(store, from, Anchor, 41 * 60 * KwhPerWattMinute, "week range starting mid-minute");
        var points = result.CumulativeEnergyKwh;
        Equal(3, points.Count);
        Equal(week.AddMinutes(14), points[0].Timestamp); // 最初の 15 分バケットで最後に積算した分
        Equal(week.AddMinutes(29), points[1].Timestamp);
        Equal(week.AddMinutes(40), points[2].Timestamp);

        // 先頭の分だけのバケットは from に丸める（範囲外へ出さない）。
        var single = await store.QueryHistoryAsync(DeviceId, from, week.AddMinutes(1), AllMetrics);
        Equal(1, single.CumulativeEnergyKwh.Count);
        Equal(from, single.CumulativeEnergyKwh[0].Timestamp);
        Near(60 * KwhPerWattMinute, single.Summary!.TotalEnergyKwh, 1e-12);

        // tick 単位の端数を持つ from（12:00:20.0000001）でも、点の時刻は元の from を下回らない（ミリ秒へ丸めた値にならない）。
        var fractionalFrom = week.AddSeconds(20).AddTicks(1);
        var fractional = await store.QueryHistoryAsync(DeviceId, fractionalFrom, week.AddMinutes(1), AllMetrics);
        Equal(1, fractional.CumulativeEnergyKwh.Count);
        Equal(fractionalFrom, fractional.CumulativeEnergyKwh[0].Timestamp);
        Check(fractional.CumulativeEnergyKwh[0].Timestamp >= fractionalFrom, "fractional from is not undercut");
        await AssertConsistent(store, fractionalFrom, Anchor.AddTicks(-1), 41 * 60 * KwhPerWattMinute, "week range with sub-millisecond ends");
    }).GetAwaiter().GetResult();

    public static void OtherDevicesAndInvalidRowsAreExcluded() => WithStore(async store =>
    {
        var other = new UpsDeviceInfo("synthetic-2", 1, 2, "Test", "UPS", "HISTORY-TEST-OTHER", 0x84, 4, 64, 64);
        var otherId = UpsDeviceIdentity.Create(other);
        for (var minute = 0; minute < 10; minute++)
        {
            await Write(store, Anchor.AddMinutes(minute), 60);
            await store.WriteAsync(Sample(Anchor.AddMinutes(minute), 600) with { Device = other }, default);
        }

        // 負の有効電力は記録されず、電力量を減らさない。
        await Write(store, Anchor.AddMinutes(10), -50);
        await store.FlushAsync();

        // 負の合計の行と sample_count = 0 の行（壊れた rollup）を直接足しても数えない。
        await using (var connection = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO telemetry_rollups_1m (device_id, bucket_utc_ms, metric, minimum, maximum, value_sum, sample_count, last_value, last_timestamp_utc_ms)
                VALUES ($device, $negative, $metric, -100, -100, -6000, 60, -100, $negative),
                       ($device, $empty, $metric, 0, 0, 0, 0, 0, $empty);
                """;
            command.Parameters.AddWithValue("$device", DeviceId);
            command.Parameters.AddWithValue("$negative", Anchor.AddMinutes(11).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$empty", Anchor.AddMinutes(12).ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$metric", (int)TelemetryMetric.ActivePowerWatts);
            await command.ExecuteNonQueryAsync();
        }

        var to = Anchor.AddMinutes(20);
        await AssertConsistent(store, Anchor, to, 10 * 60 * KwhPerWattMinute, "device A ignores other devices and invalid rows");
        Near(10 * 600 * KwhPerWattMinute, await HistoryTotal(store, otherId, Anchor, to), 1e-9);
        Near(10 * 600 * KwhPerWattMinute, await ReportTotal(store, Anchor, to, EnergyReportPeriod.Day, otherId), 1e-9);
    }).GetAwaiter().GetResult();
}
