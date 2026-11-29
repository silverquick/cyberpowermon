namespace UpsMonitor.Core;

public enum UpsEventType
{
    PowerLost,
    PowerRestored,
    BatteryLow,
    BatteryCritical,
    RuntimeLow,
    OverloadDetected,
    UpsDisconnected,
    UpsReconnected,
    VoltageAbnormal,
    HighLoadWarning,
    PowerOutageObserved, // Keep persisted event type values stable by appending new types.
}

public enum UpsEventSeverity
{
    Information,
    Warning,
    Critical,
}

public sealed record UpsEvent(
    DateTimeOffset Timestamp,
    UpsEventType Type,
    string Message,
    UpsPowerState PreviousState,
    UpsPowerState CurrentState)
{
    public UpsEventSeverity Severity => Type switch
    {
        UpsEventType.BatteryCritical or UpsEventType.OverloadDetected => UpsEventSeverity.Critical,
        UpsEventType.PowerLost or UpsEventType.PowerOutageObserved or UpsEventType.BatteryLow or UpsEventType.RuntimeLow
            or UpsEventType.UpsDisconnected or UpsEventType.VoltageAbnormal
            or UpsEventType.HighLoadWarning => UpsEventSeverity.Warning,
        _ => UpsEventSeverity.Information,
    };
}

public sealed record UpsAlertThresholds(
    double HighLoadPercent = 80.0,
    double LowVoltage = 92.0,
    double HighVoltage = 108.0,
    double LoadHysteresisPercent = 5.0,
    double VoltageHysteresisVolts = 2.0)
{
    public static UpsAlertThresholds Default { get; } = new();
}

public sealed class UpsEventDetector
{
    private TimeSpan _runtimeLowThreshold;
    private UpsAlertThresholds _alertThresholds;
    private UpsSnapshot? _previous;
    private UpsDeviceInfo? _lastDevice;
    private (bool Present, UpsPowerState State)? _lastAc;
    private bool _lowBatteryActive;
    private bool _shutdownImminentActive;
    private bool _overloadActive;
    private bool _runtimeWasLow;
    private bool _highLoadActive;
    private bool _voltageAbnormalActive;

    public UpsEventDetector(TimeSpan runtimeLowThreshold, UpsAlertThresholds? alertThresholds = null)
    {
        SetRuntimeLowThreshold(runtimeLowThreshold);
        _alertThresholds = alertThresholds ?? UpsAlertThresholds.Default;
    }

    public UpsAlertThresholds AlertThresholds => _alertThresholds;

    public void SetAlertThresholds(UpsAlertThresholds thresholds)
    {
        _alertThresholds = thresholds ?? throw new ArgumentNullException(nameof(thresholds));
    }

    public void SetRuntimeLowThreshold(TimeSpan threshold)
    {
        if (threshold < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(threshold), "Runtime low threshold cannot be negative.");
        }

        _runtimeLowThreshold = threshold;
    }

    public IReadOnlyList<UpsEvent> Observe(UpsSnapshot current)
    {
        List<UpsEvent>? events = null;
        var previous = _previous;
        var previousState = previous is null
            ? UpsPowerState.Unknown
            : UpsPowerStateEvaluator.Evaluate(previous);
        var currentState = UpsPowerStateEvaluator.Evaluate(current);

        if (current.IsConnected)
        {
            // Start fresh when the device changes. A disconnected or incomplete sample
            // cannot establish that power was restored or that an alarm cleared.
            var deviceChanged = !IsSameDevice(_lastDevice, current.Device);
            // Keep the latest path for a known device, and retain its serial number
            // when a read on the same path omits it.
            if (deviceChanged || !string.IsNullOrWhiteSpace(current.Device?.SerialNumber))
            {
                _lastDevice = current.Device;
            }

            if (deviceChanged)
            {
                _lastAc = null;
                _lowBatteryActive = false;
                _shutdownImminentActive = false;
                _overloadActive = false;
                _runtimeWasLow = false;
                _highLoadActive = false;
                _voltageAbnormalActive = false;
                previousState = UpsPowerState.Unknown;
            }

            if (previous?.IsConnected is not true || deviceChanged)
            {
                var connection = previous is null || deviceChanged ? "connected" : "reconnected";
                Add(UpsEventType.UpsReconnected, $"UPS {connection}: {current.Device?.DisplayName ?? "Unknown device"}");
            }

            var acLost = false;
            if (current.AcPresent is { } acPresent)
            {
                if (acPresent && _lastAc is { Present: false } outage)
                {
                    Add(UpsEventType.PowerRestored, "AC power restored", outage.State);
                }
                else if (!acPresent && _lastAc is { Present: true } online)
                {
                    Add(UpsEventType.PowerLost, "AC power lost", online.State);
                    acLost = true;
                }
                else if (!acPresent && _lastAc is null)
                {
                    Add(UpsEventType.PowerOutageObserved, "AC power was already absent when first checked", UpsPowerState.Unknown);
                }

                _lastAc = (acPresent, currentState);
            }

            var criticalRaised = BecameActive(current.ShutdownImminent, ref _shutdownImminentActive);
            if (criticalRaised)
            {
                Add(UpsEventType.BatteryCritical, "UPS reports shutdown imminent");
            }

            var lowRaised = BecameActive(current.LowBattery, ref _lowBatteryActive);
            if (lowRaised)
            {
                Add(UpsEventType.BatteryLow, "Battery is below the remaining capacity limit");
            }

            // An alarm that was already active on AC may now need the battery command.
            if (acLost && !criticalRaised && !lowRaised)
            {
                if (_shutdownImminentActive)
                {
                    Add(UpsEventType.BatteryCritical, "UPS reports shutdown imminent after AC power was lost");
                }
                else if (_lowBatteryActive)
                {
                    Add(UpsEventType.BatteryLow, "Battery is below the remaining capacity limit after AC power was lost");
                }
            }

            if (BecameActive(current.Overload, ref _overloadActive))
            {
                Add(UpsEventType.OverloadDetected, "UPS overload detected");
            }

            if (current.RuntimeRemaining is { } runtime && BecameActive(runtime <= _runtimeLowThreshold, ref _runtimeWasLow))
            {
                Add(UpsEventType.RuntimeLow, $"UPS runtime is at or below {_runtimeLowThreshold.TotalMinutes:0.#} minutes");
            }

            if (current.PercentLoad is { } load)
            {
                if (!_highLoadActive)
                {
                    if (load >= _alertThresholds.HighLoadPercent)
                    {
                        _highLoadActive = true;
                        Add(UpsEventType.HighLoadWarning, $"UPS load is high: {load:0.#}% (threshold: {_alertThresholds.HighLoadPercent:0.#}%)");
                    }
                }
                else
                {
                    if (load < (_alertThresholds.HighLoadPercent - _alertThresholds.LoadHysteresisPercent))
                    {
                        _highLoadActive = false;
                    }
                }
            }

            if (current.AcPresent is not false && current.InputVoltage is { } inputVoltage)
            {
                if (!_voltageAbnormalActive)
                {
                    if (inputVoltage <= _alertThresholds.LowVoltage || inputVoltage >= _alertThresholds.HighVoltage)
                    {
                        _voltageAbnormalActive = true;
                        Add(UpsEventType.VoltageAbnormal, $"Input voltage is abnormal: {inputVoltage:0.#}V (warning: <= {_alertThresholds.LowVoltage:0.#}V or >= {_alertThresholds.HighVoltage:0.#}V)");
                    }
                }
                else
                {
                    var normalLow = _alertThresholds.LowVoltage + _alertThresholds.VoltageHysteresisVolts;
                    var normalHigh = _alertThresholds.HighVoltage - _alertThresholds.VoltageHysteresisVolts;
                    if (inputVoltage > normalLow && inputVoltage < normalHigh)
                    {
                        _voltageAbnormalActive = false;
                    }
                }
            }
        }
        else if (previous?.IsConnected is true)
        {
            Add(UpsEventType.UpsDisconnected, "UPS disconnected");
        }

        _previous = current;
        return (IReadOnlyList<UpsEvent>?)events ?? Array.Empty<UpsEvent>();

        void Add(UpsEventType type, string message, UpsPowerState? from = null)
        {
            events ??= new List<UpsEvent>();
            events.Add(new UpsEvent(current.Timestamp, type, message, from ?? previousState, currentState));
        }
    }

    private static bool BecameActive(bool? reading, ref bool wasActive)
    {
        if (reading is not { } active)
        {
            return false;
        }

        var becameActive = active && !wasActive;
        wasActive = active;
        return becameActive;
    }

    private static bool IsSameDevice(UpsDeviceInfo? previous, UpsDeviceInfo? current)
    {
        if (ReferenceEquals(previous, current))
        {
            return true;
        }

        if (previous is null || current is null || previous.VendorId != current.VendorId || previous.ProductId != current.ProductId)
        {
            return false;
        }

        // Serial numbers survive USB port changes. Use the HID path if either
        // observation lacks a serial number.
        return string.IsNullOrWhiteSpace(previous.SerialNumber) || string.IsNullOrWhiteSpace(current.SerialNumber)
            ? string.Equals(previous.DevicePath, current.DevicePath, StringComparison.OrdinalIgnoreCase)
            : string.Equals(previous.SerialNumber, current.SerialNumber, StringComparison.Ordinal);
    }
}
