using UpsMonitor.Core;

namespace UpsMonitor.App;

public sealed record HistoryChartSeries(
    string DisplayName,
    string Color,
    IReadOnlyList<TelemetryHistoryPoint> Points,
    bool IsStep = false);

public sealed record HistoryChartReferenceLine(
    string DisplayName,
    string Color,
    double Value);

public sealed record HistoryEventMarker(
    DateTimeOffset Timestamp,
    string DisplayName,
    string Color);

public sealed record HistoryChartData
{
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    public required IReadOnlyList<HistoryChartSeries> Series { get; init; }
    public IReadOnlyList<HistoryChartReferenceLine> ReferenceLines { get; init; } = [];
    public IReadOnlyList<HistoryEventMarker> Events { get; init; } = [];

    /// <summary>軸ラベルとツールチップの値の書式。未指定は <c>0.##</c>。</summary>
    public string ValueFormat { get; init; } = "0.##";

    /// <summary>ツールチップの値の書式を関数で指定する（未指定は <see cref="ValueFormat"/>）。小さな正の値を 0 に見せないために使う。</summary>
    public Func<double, string>? TooltipValueFormatter { get; init; }
}

/// <summary>ツールチップが参照する点の探索。描画（WPF）に依存しないのでテストできる。</summary>
public static class HistoryChartLookup
{
    /// <summary>
    /// 通常の系列はカーソルの時刻に最も近い点。階段（<see cref="HistoryChartSeries.IsStep"/>）の系列は、
    /// 値が観測した時点で変わり次の点まで続くので、カーソルの時刻以前（同時刻を含む）で最も近い点。
    /// 階段の系列で最初の点より前なら null（まだ値が無い）。
    /// </summary>
    public static TelemetryHistoryPoint? Find(HistoryChartSeries series, DateTimeOffset target) =>
        series.IsStep ? FindAtOrBefore(series.Points, target) : FindClosest(series.Points, target);

    public static TelemetryHistoryPoint? FindAtOrBefore(IReadOnlyList<TelemetryHistoryPoint> points, DateTimeOffset target)
    {
        int low = 0, high = points.Count - 1, found = -1;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            if (points[mid].Timestamp <= target)
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found < 0 ? null : points[found];
    }

    public static TelemetryHistoryPoint? FindClosest(IReadOnlyList<TelemetryHistoryPoint> points, DateTimeOffset target)
    {
        if (points.Count == 0) return null;
        if (points.Count == 1) return points[0];

        int low = 0, high = points.Count - 1;
        while (low <= high)
        {
            int mid = low + (high - low) / 2;
            if (points[mid].Timestamp == target) return points[mid];
            if (points[mid].Timestamp < target) low = mid + 1;
            else high = mid - 1;
        }

        if (low >= points.Count) return points[points.Count - 1];
        if (high < 0) return points[0];

        var diffLow = Math.Abs((points[low].Timestamp - target).Ticks);
        var diffHigh = Math.Abs((points[high].Timestamp - target).Ticks);
        return diffLow < diffHigh ? points[low] : points[high];
    }
}

public sealed record HistoryStateTimelineData
{
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    public required IReadOnlyList<UpsStateChange> StateChanges { get; init; }
    public IReadOnlyList<HistoryEventMarker> Events { get; init; } = [];
}
