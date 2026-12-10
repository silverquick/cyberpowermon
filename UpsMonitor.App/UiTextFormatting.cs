using UpsMonitor.Core;
using UpsMonitor.Infrastructure;

namespace UpsMonitor.App;

// Pure presentation helpers; resource lookup follows the active UI language.
internal static class UiTextFormatting
{
    internal static string PowerMargin(double watts, double? voltAmperes) => voltAmperes.HasValue
        ? LocalizationManager.Format("PowerMarginWithVaFormat", watts, voltAmperes.Value)
        : LocalizationManager.Format("PowerMarginFormat", watts);

    internal static string VoltageMargin(double lowerLimit, double margin) => LocalizationManager.Format(
        margin >= 0 ? "VoltageMarginAboveFormat" : "VoltageMarginBelowFormat", lowerLimit, margin);

    internal static string CellVoltage(double voltage, int cells) =>
        LocalizationManager.Format("CellVoltageFormat", voltage, cells);

    internal static string PeriodCost(double cost, double rate) =>
        LocalizationManager.Format("PeriodCostFormat", cost, rate);

    /// <summary>
    /// kWh や kg-CO₂ など小さくなりうる量の表示。1 未満は 3 桁、1 以上は 2 桁まで。
    /// 0 でない値が 0.000 と表示されないよう、0.0005 未満は「&lt;0.001」にする。日英で同じ書式。
    /// 小数点は現在のカルチャーに従い、「&lt;0.001」の閾値も同じカルチャーで書式化する（de-DE なら &lt;0,001）。
    /// </summary>
    internal static string Amount(double value) => Amount(value, System.Globalization.CultureInfo.CurrentCulture);

    internal static string Amount(double value, System.Globalization.CultureInfo culture) => value switch
    {
        >= 1 => value.ToString("0.##", culture),
        <= 0 => "0",
        < 0.0005 => "<" + 0.001.ToString("0.000", culture),
        _ => value.ToString("0.000", culture),
    };

    internal static string EstimatedCost(double cost) => LocalizationManager.Format("EstimatedCostFormat", cost);

    internal static string HistoryStorage(HistoryStorageStatus status, string path)
    {
        if (status.Availability == HistoryStorageAvailability.Available && status.Losses.Total == 0 && !status.RollupWritePending)
            return string.Empty;

        var headline = LocalizationManager.Get(status.Availability switch
        {
            HistoryStorageAvailability.Starting => "HistoryStoreStarting",
            HistoryStorageAvailability.Available => "HistoryStoreAvailable",
            HistoryStorageAvailability.Retrying => "HistoryStoreRetrying",
            _ => "HistoryStoreStopped",
        });

        var reasonKey = status.Failure switch
        {
            HistoryStorageFailure.Contention => "HistoryStoreContention",
            HistoryStorageFailure.Access => "HistoryStoreAccess",
            HistoryStorageFailure.Capacity => "HistoryStoreCapacity",
            HistoryStorageFailure.InputOutput => "HistoryStoreInputOutput",
            HistoryStorageFailure.Corrupt => "HistoryStoreCorrupt",
            HistoryStorageFailure.UnsupportedSchema => "HistoryStoreUnsupportedSchema",
            HistoryStorageFailure.Unexpected => "HistoryStoreUnexpected",
            _ => null,
        };
        if (reasonKey is not null)
            headline = LocalizationManager.Format("HistoryStoreWithReasonFormat", headline, LocalizationManager.Get(reasonKey), path);
        if (status.RollupWritePending)
            headline += $"  {LocalizationManager.Get("HistoryStoreRollupsPending")}";

        var losses = status.Losses;
        return losses.Total == 0 ? headline : $"{headline}  {LocalizationManager.Format(
            "HistoryStoreLossFormat", losses.Snapshots, losses.HealthObservations, losses.Events)}";
    }

    internal static string EventStorageError(UpsEventSinkWriteException exception)
    {
        var details = exception.Failures.Select(failure =>
        {
            var destinationKey = failure.SinkType == typeof(FileUpsEventSink)
                ? "EventFileLog"
                : failure.SinkType == typeof(SqliteTelemetryStore)
                    ? "LocalHistoryStorage"
                    : "EventStorageDestination";
            var destination = LocalizationManager.Get(destinationKey);
            var message = failure.Error switch
            {
                HistoryEventRejectedException { StoreStopped: false } => LocalizationManager.Get("HistoryEventQueueFull"),
                HistoryEventRejectedException => LocalizationManager.Get("HistoryEventStoreStopped"),
                ObjectDisposedException when failure.SinkType == typeof(SqliteTelemetryStore) =>
                    LocalizationManager.Get("HistoryEventStoreStopped"),
                _ => failure.Error.Message,
            };
            return LocalizationManager.Format("EventStorageErrorDetailFormat", destination, message);
        });

        return LocalizationManager.Get("EventStorageError") + Environment.NewLine
            + string.Join(Environment.NewLine, details);
    }

    internal static string TestNotificationTitle(UpsEventSeverity severity) => LocalizationManager.Get(severity switch
    {
        UpsEventSeverity.Critical => "TestNotificationCriticalTitle",
        UpsEventSeverity.Warning => "TestNotificationWarningTitle",
        _ => "TestNotificationInfoTitle",
    });
}
