using UpsMonitor.Core;
using UpsMonitor.Infrastructure;

namespace UpsMonitor.App;

// WPF-free query adapter: the VM owns request cancellation, the store owns SQLite access.
internal sealed record HistoryQueries
{
    internal required Func<string, DateTimeOffset, DateTimeOffset, IReadOnlyCollection<TelemetryMetric>, CancellationToken, Task<TelemetryHistoryResult>> History { get; init; }
    internal required Func<CancellationToken, Task<TelemetryDatabaseStatistics>> Statistics { get; init; }
    internal required Func<string, DateTimeOffset, DateTimeOffset, EnergyReportPeriod, double, CancellationToken, Task<IReadOnlyList<EnergyReportItem>>> Energy { get; init; }
    internal required Func<string, DateTimeOffset, DateTimeOffset, double, double, CancellationToken, Task<PowerTroubleSummary>> Trouble { get; init; }

    internal static HistoryQueries? FromStore(SqliteTelemetryStore? store) => store is null ? null : new()
    {
        History = (device, from, to, metrics, token) =>
            Task.Run(() => store.QueryHistoryAsync(device, from, to, metrics, cancellationToken: token), token),
        Statistics = token => Task.Run(() => store.GetStatisticsAsync(token), token),
        Energy = (device, from, to, period, rate, token) =>
            Task.Run(() => store.QueryEnergyReportsAsync(device, from, to, period, rate, token), token),
        Trouble = (device, from, to, low, high, token) =>
            Task.Run(() => store.QueryPowerTroubleSummaryAsync(device, from, to, low, high, token), token),
    };
}
