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

    internal static string EstimatedCost(double cost) => LocalizationManager.Format("EstimatedCostFormat", cost);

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
            return LocalizationManager.Format("EventStorageErrorDetailFormat", destination, failure.Error.Message);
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
