using System.Buffers.Binary;

namespace OpenQCY_Desktop.Protocol;

/// <summary>
/// One complete JieLi RCSP frame:
/// <c>FE DC BA | flags | opcode | paramLen (BE16) | params | EF</c>.
/// Commands carry <c>[sequence, payload...]</c>; responses carry
/// <c>[status, sequence, payload...]</c>.
/// </summary>
public sealed record JieLiFrame(byte Flags, byte Opcode, byte[] Parameters)
{
    public bool IsResponse => (Flags & 0x80) == 0;

    public byte? Status => IsResponse && Parameters.Length >= 1 ? Parameters[0] : null;

    public byte? Sequence => IsResponse
        ? Parameters.Length >= 2 ? Parameters[1] : null
        : Parameters.Length >= 1 ? Parameters[0] : null;

    public byte[] Payload
    {
        get
        {
            var start = IsResponse ? 2 : 1;
            return Parameters.Length <= start ? [] : Parameters[start..];
        }
    }
}

/// <summary>
/// Reassembles RCSP frames from BLE notifications. Notifications may split or
/// join frames; the assembler resynchronizes on the FE DC BA magic and drops
/// frames whose trailer is not 0xEF.
/// </summary>
public sealed class JieLiFrameAssembler
{
    private const int MaximumBuffer = 4096;
    private readonly List<byte> _buffer = [];
    private readonly object _lock = new();

    public IReadOnlyList<JieLiFrame> Push(ReadOnlySpan<byte> data)
    {
        var frames = new List<JieLiFrame>();
        lock (_lock)
        {
            foreach (var value in data)
            {
                _buffer.Add(value);
            }

            while (true)
            {
                var start = FindMagic();
                if (start < 0)
                {
                    // Keep at most two bytes that may be the start of a split magic.
                    var keep = Math.Min(2, _buffer.Count);
                    _buffer.RemoveRange(0, _buffer.Count - keep);
                    break;
                }

                if (start > 0)
                {
                    _buffer.RemoveRange(0, start);
                }

                if (_buffer.Count < 8)
                {
                    break;
                }

                var parameterLength = (_buffer[5] << 8) | _buffer[6];
                var total = parameterLength + 8;
                if (_buffer.Count < total)
                {
                    if (total > MaximumBuffer)
                    {
                        _buffer.RemoveAt(0);
                        continue;
                    }

                    break;
                }

                if (_buffer[total - 1] != JieLiRcsp.Trailer)
                {
                    _buffer.RemoveAt(0);
                    continue;
                }

                frames.Add(new JieLiFrame(
                    _buffer[3],
                    _buffer[4],
                    _buffer.GetRange(7, parameterLength).ToArray()));
                _buffer.RemoveRange(0, total);
            }

            if (_buffer.Count > MaximumBuffer)
            {
                _buffer.RemoveRange(0, _buffer.Count - 3);
            }
        }

        return frames;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _buffer.Clear();
        }
    }

    private int FindMagic()
    {
        for (var index = 0; index + 2 < _buffer.Count; index++)
        {
            if (_buffer[index] == 0xFE && _buffer[index + 1] == 0xDC && _buffer[index + 2] == 0xBA)
            {
                return index;
            }
        }

        return -1;
    }
}

/// <summary>One RCSP write that implements a QCY setting.</summary>
public sealed record JieLiWrite(byte Opcode, byte[] Payload);

/// <summary>
/// JieLi RCSP codec used by QCY's JL products such as the H3S. The layout and
/// the QCY-to-RCSP routing follow the interoperability notes published by the
/// Quicky project, which were derived from the official app's RCSP library.
/// </summary>
public static class JieLiRcsp
{
    public const byte Trailer = 0xEF;
    public const byte CommandFlags = 0xC0;

    public const byte GetTargetInfoOpcode = 0x03;
    public const byte GetSysInfoOpcode = 0x07;
    public const byte SetSysInfoOpcode = 0x08;
    public const byte SetAdvOpcode = 0xC0;
    public const byte GetAdvOpcode = 0xC1;
    public const byte AdvNotifyOpcode = 0xC2;
    public const byte CustomCommandOpcode = 0xFF;

    public const uint AdvMaskBattery = 0xD21;
    public const uint AdvMaskAll = 0xFFFFFFFF;

    /// <summary>QCY functions are 0 = none; JieLi uses 0x7F for "no function".</summary>
    public const byte NoFunction = 0x7F;

    public static byte[] BuildPacket(byte opcode, byte sequence, ReadOnlySpan<byte> payload)
    {
        var parameterLength = 1 + payload.Length;
        if (parameterLength > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        var packet = new byte[parameterLength + 8];
        packet[0] = 0xFE;
        packet[1] = 0xDC;
        packet[2] = 0xBA;
        packet[3] = CommandFlags;
        packet[4] = opcode;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5, 2), (ushort)parameterLength);
        packet[7] = sequence;
        payload.CopyTo(packet.AsSpan(8));
        packet[^1] = Trailer;
        return packet;
    }

    /// <summary>QCY command block tunnelled through opcode 0xFF: [opcode, length, parameters...].</summary>
    public static byte[] QcyBlock(byte qcyOpcode, ReadOnlySpan<byte> parameters)
    {
        var block = new byte[2 + parameters.Length];
        block[0] = qcyOpcode;
        block[1] = (byte)parameters.Length;
        parameters.CopyTo(block.AsSpan(2));
        return block;
    }

    /// <summary>QCY read request tunnelled through opcode 0xFF: [FE, 01, opcode].</summary>
    public static byte[] QcyRequest(byte qcyOpcode) => [0xFE, 0x01, qcyOpcode];

    /// <summary>Decodes a strict [opcode, length, parameters...] block or returns null.</summary>
    public static QcyCommand? ParseQcyBlock(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2 || payload[1] != payload.Length - 2)
        {
            return null;
        }

        return new QcyCommand(payload[0], payload[2..].ToArray());
    }

    public static byte[] GetAdvInfo(uint mask)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, mask);
        return payload;
    }

    /// <summary>LTV entry for SetADV: [dataLength + 1, type, data...].</summary>
    public static byte[] AdvLtv(byte type, ReadOnlySpan<byte> data)
    {
        var payload = new byte[2 + data.Length];
        payload[0] = (byte)(data.Length + 1);
        payload[1] = type;
        data.CopyTo(payload.AsSpan(2));
        return payload;
    }

    public static byte[] TimeSync(DateTimeOffset time)
    {
        Span<byte> seconds = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(seconds, (uint)time.ToUnixTimeSeconds());
        return AdvLtv(0x07, seconds);
    }

    public static byte[] GetTargetInfo() => [0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    /// <summary>GetSysInfo for the EQ attribute (function 0xFF, mask 0x10).</summary>
    public static byte[] GetEqualizer() => [0xFF, 0x00, 0x00, 0x00, 0x10];

    /// <summary>
    /// SetSysInfo EQ payload: [0xFF, length, 0x04, mode, ten gain bytes].
    /// Preset modes send 0x7F ("unchanged") for every gain; custom mode 0xFF sends
    /// signed gains in tenths of a decibel, the unit the official app reads back.
    /// </summary>
    public static byte[] SetEqualizer(byte mode, IReadOnlyList<double>? gains = null)
    {
        var payload = new byte[3 + 11];
        payload[0] = 0xFF;
        payload[1] = 12;
        payload[2] = 0x04;
        payload[3] = mode;
        for (var index = 0; index < 10; index++)
        {
            payload[4 + index] = mode == CustomEqualizerMode && gains is not null && index < gains.Count
                ? unchecked((byte)(sbyte)Math.Clamp((int)Math.Round(gains[index] * 10), -120, 120))
                : NoFunction;
        }

        return payload;
    }

    public const byte CustomEqualizerMode = 0xFF;

    /// <summary>
    /// Decodes a GetSysInfo EQ response: [function, LTVs...] where the EQ LTV is
    /// [length, 0x04, mode, gains...]. Returns the mode and gains in dB.
    /// </summary>
    public static (byte Mode, double[] Gains)? ParseEqualizer(ReadOnlySpan<byte> payload)
    {
        var offset = payload.Length > 0 && payload[0] == 0xFF ? 1 : 0;
        while (offset + 2 < payload.Length)
        {
            var length = payload[offset];
            var type = payload[offset + 1];
            if (length < 2 || offset + 1 + length > payload.Length)
            {
                return null;
            }

            if (type == 0x04)
            {
                var data = payload.Slice(offset + 2, length - 1);
                var mode = data[0];
                // Gains are signed tenths of a decibel; 0x7F means "unchanged" (0 dB).
                var gains = data[1..].ToArray()
                    .Select(value => value == NoFunction ? 0d : (sbyte)value / 10d)
                    .ToArray();
                return (mode, gains);
            }

            offset += 1 + length;
        }

        return null;
    }

    /// <summary>
    /// Converts a GetADV/ADV-notify payload into equivalent QCY commands so the
    /// device client can treat both protocol families the same way.
    /// </summary>
    public static IReadOnlyList<QcyCommand> ParseAdvInfo(ReadOnlySpan<byte> payload)
    {
        var commands = new List<QcyCommand>();
        var offset = 0;
        while (offset + 2 <= payload.Length)
        {
            var length = payload[offset];
            if (length == 0)
            {
                break;
            }

            var type = payload[offset + 1];
            var dataLength = length - 1;
            if (offset + 2 + dataLength > payload.Length)
            {
                break;
            }

            var data = payload.Slice(offset + 2, dataLength);
            offset += length + 1;
            switch (type)
            {
                case 0x00 when data.Length > 0:
                    var left = data[0];
                    var right = data.Length > 1 ? data[1] : left;
                    var box = data.Length > 2 ? data[2] : (byte)0;
                    commands.Add(new QcyCommand(0x2F, [left, right, box]));
                    break;
                case 0x01 when data.Length > 0:
                    commands.Add(new QcyCommand(0x18, data.ToArray()));
                    break;
                case 0x02:
                    var pairs = new List<byte>();
                    for (var index = 0; index + 3 <= data.Length; index += 3)
                    {
                        var keyId = SideClicksToKeyId(data[index], data[index + 1]);
                        if (keyId.HasValue)
                        {
                            pairs.Add(keyId.Value);
                            pairs.Add(data[index + 2] == NoFunction ? (byte)0 : data[index + 2]);
                        }
                    }

                    if (pairs.Count > 0)
                    {
                        commands.Add(new QcyCommand(0x2B, [.. pairs]));
                    }

                    break;
                case 0x05 when data.Length > 0:
                    // Game mode uses inverted polarity on legacy JL firmware: 2 = on.
                    commands.Add(new QcyCommand(0x09, [data[0] == 0x02 ? (byte)0x01 : (byte)0x02]));
                    break;
                case 0x08 when data.Length > 0:
                    commands.Add(new QcyCommand(0x06, [data[0]]));
                    break;
                case 0x0A when data.Length > 0:
                    commands.Add(new QcyCommand(0x10, [data[0] == 0x02 ? (byte)0x01 : (byte)0x02]));
                    break;
                case 0x0B when data.Length > 0:
                    commands.Add(new QcyCommand(AdvNoiseModeOpcode, [data[0]]));
                    break;
                case 0x0C when data.Length > 0:
                    commands.Add(new QcyCommand(0x16, [data[0]]));
                    break;
            }
        }

        return commands;
    }

    /// <summary>Synthetic opcode for the JL ADV noise register (0 = off, 1 = ANC, 2 = transparency).</summary>
    public const byte AdvNoiseModeOpcode = 0xA2;

    /// <summary>Synthetic opcode for the JL native equalizer state.</summary>
    public const byte EqualizerOpcode = 0xA1;

    /// <summary>
    /// Maps a QCY setting to legacy-JL writes. Settings without an ADV register
    /// (ANC scenes, LDAC, multipoint, auto power-off, prompt volume) are tunnelled
    /// as QCY blocks through opcode 0xFF.
    /// </summary>
    public static IReadOnlyList<JieLiWrite> RouteSetting(byte qcyOpcode, ReadOnlySpan<byte> parameters)
    {
        var first = parameters.Length > 0 ? parameters[0] : (byte)0;
        switch (qcyOpcode)
        {
            case 0x06:
                return [new(SetAdvOpcode, AdvLtv(0x08, [first == 0x01 ? (byte)0x01 : (byte)0x02]))];
            case 0x09:
                return [new(SetAdvOpcode, AdvLtv(0x05, [first == 0x01 ? (byte)0x02 : (byte)0x01]))];
            case 0x10:
                return [new(SetAdvOpcode, AdvLtv(0x0A, [first == 0x01 ? (byte)0x02 : (byte)0x01]))];
            case 0x16:
                return [new(SetAdvOpcode, AdvLtv(0x0C, [first]))];
            case 0x2B:
                var writes = new List<JieLiWrite>();
                for (var index = 0; index + 1 < parameters.Length; index += 2)
                {
                    var sideClicks = KeyIdToSideClicks(parameters[index]);
                    if (sideClicks is null)
                    {
                        continue;
                    }

                    var function = parameters[index + 1] == 0 ? NoFunction : parameters[index + 1];
                    writes.Add(new(SetAdvOpcode, AdvLtv(0x02, [sideClicks.Value.Side, sideClicks.Value.Clicks, function])));
                }

                return writes;
            default:
                return [new(CustomCommandOpcode, QcyBlock(qcyOpcode, parameters))];
        }
    }

    /// <summary>Settings that legacy JL firmware reports through GetADV instead of QCY reads.</summary>
    public static bool IsAdvReadable(byte qcyOpcode) =>
        qcyOpcode is 0x2F or 0x2B or 0x06 or 0x10 or 0x09 or 0x16 or 0x18;

    public static (byte Side, byte Clicks)? KeyIdToSideClicks(byte keyId) => keyId switch
    {
        0x01 => (1, 1),
        0x02 => (2, 1),
        0x03 => (1, 2),
        0x04 => (2, 2),
        0x05 => (1, 3),
        0x06 => (2, 3),
        _ => null,
    };

    public static byte? SideClicksToKeyId(byte side, byte clicks) => (side, clicks) switch
    {
        (1, 1) => 0x01,
        (2, 1) => 0x02,
        (1, 2) => 0x03,
        (2, 2) => 0x04,
        (1, 3) => 0x05,
        (2, 3) => 0x06,
        _ => null,
    };

    /// <summary>
    /// Extracts the firmware version from a GetTargetInfo response. Attribute
    /// 0x05 holds a BE16 version whose four nibbles form "a.b.c.d".
    /// </summary>
    public static string? ParseTargetVersion(ReadOnlySpan<byte> payload)
    {
        var offset = 0;
        while (offset + 2 <= payload.Length)
        {
            var length = payload[offset];
            if (length == 0 || offset + 1 + length > payload.Length)
            {
                return null;
            }

            var type = payload[offset + 1];
            var data = payload.Slice(offset + 2, length - 1);
            if (type == 0x05 && data.Length >= 2)
            {
                var version = (data[0] << 8) | data[1];
                return $"{(version >> 12) & 0xF}.{(version >> 8) & 0xF}.{(version >> 4) & 0xF}.{version & 0xF}";
            }

            offset += 1 + length;
        }

        return null;
    }
}
