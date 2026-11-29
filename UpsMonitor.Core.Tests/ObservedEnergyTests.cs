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

    private static async Task<double> ReportTotal(SqliteTelemetryStore store, DateTimeOffset from, DateTimeOffset to, EnergyReportPeriod period) =>
        (await store.QueryEnergyReportsAsync(DeviceId, from, to, period, 30)).Sum(item => item.EnergyKwh);

    /// <summary>要約・累積グラフ・日次・月次レポートの合計が同じ値になることを確かめる。</summary>
    private static async Task AssertConsistent(SqliteTelemetryStore store, DateTimeOffset from, DateTimeOffset to, double expectedKwh, string label)
    {
        var result = await store.QueryHistoryAsync(DeviceId, from, to, AllMetrics);
        Near(expectedKwh, result.Summary!.TotalEnergyKwh, 1e-9);
        Near(expectedKwh, result.CumulativeEnergyKwh[^1].Average, 1e-9);
        Near(expectedKwh, await ReportTotal(store, from, to, EnergyReportPeriod.Day), 1e-9);
        Near(expectedKwh, await ReportTotal(store, from, to, EnergyReportPeriod.Month), 1e-9);
        for (var i = 1; i < result.CumulativeEnergyKwh.Count; i++)
        {
            Check(result.CumulativeEnergyKwh[i].Average >= result.CumulativeEnergyKwh[i - 1].Average, $"{label}: cumulative is monotonic");
            Check(result.CumulativeEnergyKwh[i].Timestamp > result.CumulativeEnergyKwh[i - 1].Timestamp, $"{label}: cumulative timestamps ascend");
        }
    }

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
}
