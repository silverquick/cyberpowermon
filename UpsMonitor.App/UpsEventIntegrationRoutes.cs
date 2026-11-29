using UpsMonitor.Core;
using UpsMonitor.Infrastructure;

namespace UpsMonitor.App;

internal sealed class UpsEventIntegrationRoutes(AppConfiguration configuration)
{
    private bool _batteryAlarmRouted;
    private bool _loadAlarmRouted;

    public void BeginObservation()
    {
        _batteryAlarmRouted = false;
        _loadAlarmRouted = false;
    }

    public (bool SendWebhook, string? Command) Select(UpsEventType type, UpsSnapshot snapshot)
    {
        // Both battery events share one Webhook and one command setting. The
        // detector emits the critical event first when both appear together.
        var batteryAlarm = type is UpsEventType.BatteryCritical or UpsEventType.BatteryLow;
        var firstBatteryAlarm = batteryAlarm && !_batteryAlarmRouted;
        _batteryAlarmRouted |= batteryAlarm;

        var loadAlarm = type is UpsEventType.OverloadDetected or UpsEventType.HighLoadWarning;
        var firstLoadAlarm = loadAlarm && !_loadAlarmRouted;
        _loadAlarmRouted |= loadAlarm;

        var webhook = configuration.Webhook;
        var sendWebhook = webhook.Enabled && type switch
        {
            UpsEventType.PowerLost or UpsEventType.PowerOutageObserved => webhook.NotifyOnPowerLost,
            UpsEventType.PowerRestored => webhook.NotifyOnPowerRestored,
            UpsEventType.BatteryCritical or UpsEventType.BatteryLow => firstBatteryAlarm && webhook.NotifyOnBatteryLow,
            UpsEventType.OverloadDetected or UpsEventType.HighLoadWarning => firstLoadAlarm && webhook.NotifyOnHighLoad,
            _ => false,
        };

        var external = configuration.ExternalCommand;
        var command = external.Enabled ? type switch
        {
            // An outage command requires a measured change in AC state.
            UpsEventType.PowerLost => external.CommandOnPowerLost,
            UpsEventType.PowerRestored => external.CommandOnPowerRestored,
            UpsEventType.BatteryCritical or UpsEventType.BatteryLow
                when firstBatteryAlarm && snapshot.AcPresent is not true => external.CommandOnBatteryLow,
            UpsEventType.HighLoadWarning => external.CommandOnHighLoad,
            UpsEventType.VoltageAbnormal => external.CommandOnVoltageAbnormal,
            _ => null,
        } : null;

        return (sendWebhook, command);
    }
}
