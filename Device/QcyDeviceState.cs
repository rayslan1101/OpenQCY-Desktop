using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Device;

public enum QcyWearDetectionProtocol
{
    Unknown,
    Legacy,
    WearingDetection,
}

public sealed record QcyBatteryState(
    byte? Left,
    byte? Right,
    byte? Case,
    bool LeftCharging = false,
    bool RightCharging = false,
    bool CaseCharging = false);

public sealed record QcyDeviceState
{
    public QcyDeviceModel Model { get; init; } = QcyDeviceModels.MeloBudsN70;
    public bool IsConnected { get; init; }
    public string DeviceName { get; init; } = "QCY device";
    public QcyBatteryState Battery { get; init; } = new(null, null, null);
    public string? FirmwareVersion { get; init; }
    public bool? WearDetectionEnabled { get; init; }
    public QcyWearDetectionProtocol WearDetectionProtocol { get; init; }
    public QcyWearingDetection? WearingDetection { get; init; }
    public QcyNoiseControlState? NoiseControl { get; init; }
    public QcyNoiseMode? NoiseMode => NoiseControl?.Mode;
    public bool? GameModeEnabled { get; init; }
    public bool? SleepModeEnabled { get; init; }
    public bool? LdacEnabled { get; init; }
    public bool? MultipointEnabled { get; init; }
    public bool? WindDetectionEnabled { get; init; }
    public byte? PromptVolume { get; init; }
    public byte PromptVolumeMaximum { get; init; } = 100;
    public ushort? AutoPowerOffMinutes { get; init; }
    public IReadOnlyDictionary<byte, byte> KeyFunctions { get; init; } = new Dictionary<byte, byte>();
    public byte? EqualizerPreset { get; init; }
    public IReadOnlyList<double> EqualizerGains { get; init; } = [];

    /// <summary>The device confirmed it can read or write its equalizer on this connection.</summary>
    public bool EqualizerChannelConfirmed { get; init; }

    /// <summary>The device answered a key-mapping read on this connection.</summary>
    public bool KeyFunctionsConfirmed { get; init; }

    /// <summary>Settings the device actually answered, so the UI can hide the others.</summary>
    public IReadOnlySet<byte> ConfirmedOpcodes { get; init; } = new HashSet<byte>();
}
