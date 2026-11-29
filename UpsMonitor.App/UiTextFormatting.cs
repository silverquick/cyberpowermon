using UpsMonitor.Core;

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
    /// </summary>
    internal static string Amount(double value) => value switch
    {
        >= 1 => value.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture),
        <= 0 => "0",
        < 0.0005 => "<0.001",
        _ => value.ToString("0.000", System.Globalization.CultureInfo.CurrentCulture),
    };

    internal static string EstimatedCost(double cost) => LocalizationManager.Format("EstimatedCostFormat", cost);

    internal static string TestNotificationTitle(UpsEventSeverity severity) => LocalizationManager.Get(severity switch
    {
        UpsEventSeverity.Critical => "TestNotificationCriticalTitle",
        UpsEventSeverity.Warning => "TestNotificationWarningTitle",
        _ => "TestNotificationInfoTitle",
    });
}
