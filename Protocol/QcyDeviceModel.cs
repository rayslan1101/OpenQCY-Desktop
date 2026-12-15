namespace OpenQCY_Desktop.Protocol;

/// <summary>
/// The control protocol family a QCY product speaks. It is derived from the
/// vendor ID that the product advertises in its QCY manufacturer data.
/// </summary>
public enum QcyProtocolFamily
{
    /// <summary>QCY framed commands on service A001 (MeloBuds N70 and most QCC/BES products).</summary>
    Standard,

    /// <summary>JieLi RCSP on service A002 with legacy "ADV" setting opcodes (QCY H3S).</summary>
    JieLiAdv,

    /// <summary>JieLi RCSP on service A002 with QCY commands tunnelled through opcode 0xFF.</summary>
    JieLiTunnel,
}

/// <summary>Which form factor the product has. Headphones have no charging case.</summary>
public enum QcyFormFactor
{
    Earbuds,
    Headphones,
}

/// <summary>A gesture the UI can remap, with the QCY key ID it is stored under.</summary>
public sealed record QcyGestureSlot(byte KeyId, string Label, string DefaultAction);

/// <summary>
/// Everything that differs between supported products: identity, transport,
/// ANC scene bytes, equalizer layout, gesture slots and available settings.
/// Unknown capabilities stay disabled instead of sending guessed commands.
/// </summary>
public sealed record QcyDeviceModel
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string ShortName { get; init; }
    public required IReadOnlyList<ushort> VendorIds { get; init; }
    public required IReadOnlyList<string> NameHints { get; init; }
    public required QcyProtocolFamily Family { get; init; }
    public required QcyFormFactor FormFactor { get; init; }

    /// <summary>ANC scene parameter bytes [subScene, noiseValue] for each cancellation mode.</summary>
    public required IReadOnlyDictionary<QcyNoiseCancellationMode, (byte SubScene, byte NoiseValue)> AncScenes { get; init; }

    /// <summary>Transparency parameters [subScene, noiseValue].</summary>
    public (byte SubScene, byte NoiseValue) TransparencyScene { get; init; } = (0x01, 0x04);

    public required IReadOnlyList<string> EqualizerFrequencyLabels { get; init; }

    /// <summary>Preset names in the order of the firmware preset index.</summary>
    public required IReadOnlyList<string> EqualizerPresets { get; init; }

    public double EqualizerMinimumGain { get; init; } = -8;
    public double EqualizerMaximumGain { get; init; } = 8;

    /// <summary>Touch actions in the order of the firmware function index.</summary>
    public required IReadOnlyList<string> TouchActions { get; init; }

    public required IReadOnlyList<QcyGestureSlot> GestureSlots { get; init; }

    public bool SupportsWearDetection { get; init; }
    public bool SupportsGameMode { get; init; }
    public bool SupportsSleepMode { get; init; }
    public bool SupportsWindDetection { get; init; }
    public bool SupportsPromptVolume { get; init; }
    public bool SupportsLdac { get; init; } = true;
    public bool SupportsMultipoint { get; init; } = true;
    public bool SupportsAutoPowerOff { get; init; } = true;

    public bool HasCase => FormFactor == QcyFormFactor.Earbuds;
    public bool IsJieLi => Family is QcyProtocolFamily.JieLiAdv or QcyProtocolFamily.JieLiTunnel;

    public Guid ControlService => IsJieLi ? QcyUuids.JieLiService : QcyUuids.MainService;

    public bool Matches(ushort vendorId) => VendorIds.Contains(vendorId);

    public bool MatchesName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        NameHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase));
}

public static class QcyDeviceModels
{
    private static readonly string[] CommonTouchActions =
    [
        "No action",
        "Play / pause",
        "Previous track",
        "Next track",
        "Voice assistant",
        "Volume up",
        "Volume down",
    ];

    public static readonly QcyDeviceModel MeloBudsN70 = new()
    {
        Id = "n70",
        DisplayName = "QCY MeloBuds N70",
        ShortName = "MeloBuds N70",
        VendorIds = [QcyUuids.N70BlackVendorId, QcyUuids.N70AlternateVendorId],
        NameHints = ["N70", "MeloBuds N70", "HT18"],
        Family = QcyProtocolFamily.Standard,
        FormFactor = QcyFormFactor.Earbuds,
        AncScenes = new Dictionary<QcyNoiseCancellationMode, (byte, byte)>
        {
            [QcyNoiseCancellationMode.Adaptive] = (0x05, 0x00),
            [QcyNoiseCancellationMode.Indoor] = (0x01, 0x02),
            [QcyNoiseCancellationMode.Commuting] = (0x02, 0x02),
            [QcyNoiseCancellationMode.Noisy] = (0x03, 0x02),
            [QcyNoiseCancellationMode.AntiWind] = (0x04, 0x00),
        },
        EqualizerFrequencyLabels = ["31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"],
        EqualizerPresets = ["Spatial audio", "Default", "Soft stage", "Pop", "Bass boost", "Rock", "Soft", "Classical"],
        TouchActions = [.. CommonTouchActions, "Game mode", "Noise control"],
        GestureSlots =
        [
            new(0x03, "Double tap · left", "Play / pause"),
            new(0x04, "Double tap · right", "Next track"),
            new(0x09, "Press and hold · left", "Noise control"),
            new(0x0A, "Press and hold · right", "Voice assistant"),
        ],
        SupportsWearDetection = true,
        SupportsGameMode = true,
        SupportsSleepMode = true,
        SupportsWindDetection = true,
        SupportsPromptVolume = true,
    };

    /// <summary>
    /// QCY H3S over-ear ANC headphones (vendor ID 16764 / 0x417C, JieLi chipset).
    /// Feature set and scene bytes follow QCY's own product database: five ANC
    /// scenes, transparency, a ten-band equalizer with seven presets, single/double/
    /// triple touch mapping, LDAC, dual-device connection and auto power-off.
    /// </summary>
    public static readonly QcyDeviceModel H3S = new()
    {
        Id = "h3s",
        DisplayName = "QCY H3S",
        ShortName = "H3S",
        VendorIds = [QcyUuids.H3SVendorId],
        NameHints = ["H3S", "H3 S"],
        Family = QcyProtocolFamily.JieLiAdv,
        FormFactor = QcyFormFactor.Headphones,
        AncScenes = new Dictionary<QcyNoiseCancellationMode, (byte, byte)>
        {
            // H3S numbers its scenes differently from the N70: 1 = noisy, 3 = indoor.
            [QcyNoiseCancellationMode.Adaptive] = (0x05, 0x00),
            [QcyNoiseCancellationMode.Noisy] = (0x01, 0x02),
            [QcyNoiseCancellationMode.Commuting] = (0x02, 0x02),
            [QcyNoiseCancellationMode.Indoor] = (0x03, 0x02),
            [QcyNoiseCancellationMode.AntiWind] = (0x04, 0x00),
        },
        TransparencyScene = (0x01, 0x04),
        EqualizerFrequencyLabels = ["32", "64", "125", "250", "500", "1k", "2k", "4k", "8k", "16k"],
        EqualizerPresets = ["Spatial audio", "Default", "Pop", "Bass boost", "Rock", "Soft", "Classical"],
        TouchActions = [.. CommonTouchActions, "Noise control"],
        GestureSlots =
        [
            new(0x01, "Single tap · left", "Play / pause"),
            new(0x02, "Single tap · right", "Play / pause"),
            new(0x03, "Double tap · left", "Previous track"),
            new(0x04, "Double tap · right", "Next track"),
            new(0x05, "Triple tap · left", "Voice assistant"),
            new(0x06, "Triple tap · right", "Noise control"),
        ],
        SupportsWearDetection = false,
        SupportsGameMode = false,
        SupportsSleepMode = false,
        SupportsWindDetection = false,
        SupportsPromptVolume = false,
    };

    public static IReadOnlyList<QcyDeviceModel> All { get; } = [MeloBudsN70, H3S];

    public static QcyDeviceModel? FromVendorId(ushort vendorId) =>
        All.FirstOrDefault(model => model.Matches(vendorId));

    public static QcyDeviceModel? FromName(string? name) =>
        All.FirstOrDefault(model => model.MatchesName(name));

    public static bool IsSupported(ushort vendorId) => FromVendorId(vendorId) is not null;

    /// <summary>
    /// Mirrors the official app's chipset detection from the advertised vendor ID.
    /// </summary>
    public static QcyProtocolFamily DetectFamily(ushort vendorId)
    {
        if ((vendorId & 0x80F0) == 0x8070)
        {
            return QcyProtocolFamily.JieLiTunnel;
        }

        if ((vendorId & 0xF0) == 0x70 || vendorId == 0x200)
        {
            return QcyProtocolFamily.JieLiAdv;
        }

        return QcyProtocolFamily.Standard;
    }
}
