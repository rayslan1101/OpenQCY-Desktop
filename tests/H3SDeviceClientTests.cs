using System.Buffers.Binary;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Tests;

/// <summary>
/// Drives the real <see cref="QcyDeviceClient"/> against a simulated H3S that
/// speaks JieLi RCSP on A002, including fragmented notifications.
/// </summary>
[TestClass]
public sealed class H3SDeviceClientTests
{
    [TestMethod]
    public async Task ReadsInitialStateFromSimulatedH3S()
    {
        var device = new SimulatedH3S();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);
        var state = client.State;

        Assert.AreSame(QcyDeviceModels.H3S, state.Model);
        Assert.AreEqual((byte?)76, state.Battery.Left);
        Assert.AreEqual((byte?)76, state.Battery.Right);
        Assert.IsNull(state.Battery.Case);
        Assert.AreEqual("1.0.2.5", state.FirmwareVersion);
        Assert.AreEqual(QcyNoiseMode.NoiseCancellation, state.NoiseMode);
        Assert.AreEqual(QcyNoiseCancellationMode.Commuting, state.NoiseControl!.CancellationMode);
        Assert.AreEqual(true, state.LdacEnabled);
        Assert.AreEqual(false, state.MultipointEnabled);
        Assert.AreEqual((ushort?)30, state.AutoPowerOffMinutes);
        Assert.AreEqual((byte?)1, state.EqualizerPreset);
        Assert.AreEqual(10, state.EqualizerGains.Count);
        Assert.IsTrue(state.EqualizerChannelConfirmed);
        Assert.IsTrue(state.KeyFunctionsConfirmed);
        Assert.AreEqual((byte)1, state.KeyFunctions[0x01]);
        Assert.AreEqual((byte)3, state.KeyFunctions[0x04]);
        Assert.AreEqual((byte)0, state.KeyFunctions[0x06]);
        Assert.IsTrue(device.ReceivedTimeSync);
    }

    [TestMethod]
    public async Task SwitchesAncScenesWithH3SByteLayout()
    {
        var device = new SimulatedH3S();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);

        await client.SetNoiseModeAsync(QcyNoiseMode.NoiseCancellation, QcyNoiseCancellationMode.Indoor);
        CollectionAssert.AreEqual(new byte[] { 0x01, 0x03, 0x02 }, device.Anc);
        Assert.AreEqual(QcyNoiseCancellationMode.Indoor, client.State.NoiseControl!.CancellationMode);

        await client.SetNoiseModeAsync(QcyNoiseMode.Transparency);
        CollectionAssert.AreEqual(new byte[] { 0x03, 0x01, 0x04 }, device.Anc);

        await client.SetNoiseModeAsync(QcyNoiseMode.Normal);
        CollectionAssert.AreEqual(new byte[] { 0x02, 0x00, 0x00 }, device.Anc);
        Assert.AreEqual(QcyNoiseMode.Normal, client.State.NoiseMode);
    }

    [TestMethod]
    public async Task WritesTogglesAndAutoPowerOff()
    {
        var device = new SimulatedH3S();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);

        await client.SetLdacAsync(false);
        await client.SetMultipointAsync(true);
        await client.SetAutoPowerOffAsync(60);

        Assert.IsFalse(device.Ldac);
        Assert.IsTrue(device.Multipoint);
        Assert.AreEqual((ushort)60, device.AutoOffMinutes);
        Assert.AreEqual(false, client.State.LdacEnabled);
        Assert.AreEqual(true, client.State.MultipointEnabled);
        Assert.AreEqual((ushort?)60, client.State.AutoPowerOffMinutes);
    }

    [TestMethod]
    public async Task RemapsGesturesThroughAdvWrites()
    {
        var device = new SimulatedH3S();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);

        var mappings = new Dictionary<byte, byte>(client.State.KeyFunctions)
        {
            [0x03] = 0x05, // left double tap → volume up
            [0x06] = 0x07, // right triple tap → noise control
        };
        await client.SetKeyFunctionsAsync(mappings);

        Assert.AreEqual((byte)0x05, device.Keys[(1, 2)]);
        Assert.AreEqual((byte)0x07, device.Keys[(2, 3)]);
        Assert.AreEqual((byte)0x05, client.State.KeyFunctions[0x03]);
        Assert.AreEqual((byte)0x07, client.State.KeyFunctions[0x06]);
    }

    [TestMethod]
    public async Task AppliesEqualizerPresetAndCustomCurve()
    {
        var device = new SimulatedH3S();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);

        await client.SetEqualizerPresetAsync(3);
        Assert.AreEqual((byte)3, device.EqMode);
        Assert.AreEqual((byte?)3, client.State.EqualizerPreset);

        double[] curve = [4, 3, 1, 0, -1, -2, 0, 2, 3, 5];
        await client.SetCustomEqualizerAsync(curve);
        Assert.AreEqual(JieLiRcsp.CustomEqualizerMode, device.EqMode);
        CollectionAssert.AreEqual(curve, client.State.EqualizerGains.ToArray());
    }

    [TestMethod]
    public async Task RejectedCommandIsNotReportedAsApplied()
    {
        var device = new SimulatedH3S { RejectLdac = true };
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.H3S);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.SetLdacAsync(false));
        Assert.IsTrue(device.Ldac);
    }

    [TestMethod]
    public void InfersH3SFromJieLiServiceCharacteristics()
    {
        Assert.AreSame(QcyDeviceModels.H3S, QcyDeviceClient.InferModel(new SimulatedH3S()));
    }
}

/// <summary>
/// Minimal JieLi RCSP firmware model of the QCY H3S. Responses are split into
/// small notifications to exercise frame reassembly.
/// </summary>
internal sealed class SimulatedH3S : IBluetoothDeviceConnection
{
    private readonly JieLiFrameAssembler _assembler = new();

    public byte[] Anc { get; private set; } = [0x01, 0x02, 0x02];
    public bool Ldac { get; private set; } = true;
    public bool Multipoint { get; private set; }
    public ushort AutoOffMinutes { get; private set; } = 30;
    public byte EqMode { get; private set; } = 1;
    public sbyte[] EqGains { get; private set; } = new sbyte[10];
    public bool ReceivedTimeSync { get; private set; }
    public bool RejectLdac { get; init; }

    public Dictionary<(byte Side, byte Clicks), byte> Keys { get; } = new()
    {
        [(1, 1)] = 1,
        [(2, 1)] = 1,
        [(1, 2)] = 2,
        [(2, 2)] = 3,
        [(1, 3)] = 4,
        [(2, 3)] = JieLiRcsp.NoFunction,
    };

    public string Name => "QCY H3S";
    public ulong BluetoothAddress => 0x112233445566;
    public bool IsConnected => true;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
    [
        new(QcyUuids.JieLiCommand, false, true, false),
        new(QcyUuids.JieLiNotification, false, false, true),
    ];

    public event EventHandler? Disconnected { add { } remove { } }
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        Assert.AreEqual(QcyUuids.JieLiCommand, characteristicUuid);
        var frames = _assembler.Push(value.Span);
        _ = Task.Run(async () =>
        {
            await Task.Delay(5);
            foreach (var frame in frames)
            {
                Handle(frame);
            }
        });
        return Task.CompletedTask;
    }

    private void Handle(JieLiFrame frame)
    {
        var sequence = frame.Sequence!.Value;
        var payload = frame.Payload;
        switch (frame.Opcode)
        {
            case JieLiRcsp.GetTargetInfoOpcode:
                Respond(frame.Opcode, sequence, 0, Convert.FromHexString("03051025"));
                break;
            case JieLiRcsp.SetAdvOpcode:
                var type = payload[1];
                if (type == 0x07)
                {
                    ReceivedTimeSync = true;
                }
                else if (type == 0x02)
                {
                    Keys[(payload[2], payload[3])] = payload[4];
                }

                Respond(frame.Opcode, sequence, 0, []);
                break;
            case JieLiRcsp.GetAdvOpcode:
                var mask = BinaryPrimitives.ReadUInt32BigEndian(payload);
                var response = new List<byte> { 0x04, 0x00, 76, 76, 0 };
                if (mask != JieLiRcsp.AdvMaskBattery)
                {
                    response.Add(0x13);
                    response.Add(0x02);
                    foreach (var pair in Keys)
                    {
                        response.AddRange([pair.Key.Side, pair.Key.Clicks, pair.Value]);
                    }

                    response.AddRange([0x09, 0x0B, Anc[0] == 0x02 ? (byte)0 : Anc[0] == 0x03 ? (byte)2 : (byte)1, 6, 0, 0, 0, 10, 0, 5]);
                }

                Respond(frame.Opcode, sequence, 0, [.. response]);
                break;
            case JieLiRcsp.CustomCommandOpcode:
                HandleQcy(sequence, payload);
                break;
            case JieLiRcsp.GetSysInfoOpcode:
                Respond(frame.Opcode, sequence, 0, EqualizerPayload());
                break;
            case JieLiRcsp.SetSysInfoOpcode:
                EqMode = payload[3];
                if (EqMode == JieLiRcsp.CustomEqualizerMode)
                {
                    EqGains = payload[4..14].Select(value => (sbyte)value).ToArray();
                }

                Respond(frame.Opcode, sequence, 0, []);
                break;
            default:
                Respond(frame.Opcode, sequence, 1, []);
                break;
        }
    }

    private void HandleQcy(byte sequence, byte[] payload)
    {
        if (payload[0] == 0xFE)
        {
            var state = payload[2] switch
            {
                0x17 => JieLiRcsp.QcyBlock(0x17, Anc),
                0x23 => JieLiRcsp.QcyBlock(0x23, [Ldac ? (byte)1 : (byte)2]),
                0x24 => JieLiRcsp.QcyBlock(0x24, [Multipoint ? (byte)1 : (byte)2]),
                0x14 => JieLiRcsp.QcyBlock(0x14, [(byte)AutoOffMinutes, (byte)(AutoOffMinutes >> 8), 0, 0]),
                _ => null,
            };
            Respond(JieLiRcsp.CustomCommandOpcode, sequence, state is null ? (byte)1 : (byte)0, state ?? []);
            return;
        }

        var parameters = payload[2..];
        switch (payload[0])
        {
            case 0x17:
                Anc = parameters;
                break;
            case 0x23 when RejectLdac:
                Respond(JieLiRcsp.CustomCommandOpcode, sequence, 2, []);
                return;
            case 0x23:
                Ldac = parameters[0] == 1;
                break;
            case 0x24:
                Multipoint = parameters[0] == 1;
                break;
            case 0x14:
                AutoOffMinutes = BinaryPrimitives.ReadUInt16LittleEndian(parameters);
                break;
        }

        Respond(JieLiRcsp.CustomCommandOpcode, sequence, 0, []);
    }

    private byte[] EqualizerPayload()
    {
        var payload = new List<byte> { 0xFF, 12, 0x04, EqMode };
        payload.AddRange(EqMode == JieLiRcsp.CustomEqualizerMode
            ? EqGains.Select(value => (byte)value)
            : Enumerable.Repeat(JieLiRcsp.NoFunction, 10));
        return [.. payload];
    }

    private void Respond(byte opcode, byte sequence, byte status, byte[] payload)
    {
        var parameterLength = 2 + payload.Length;
        var packet = new byte[parameterLength + 8];
        packet[0] = 0xFE;
        packet[1] = 0xDC;
        packet[2] = 0xBA;
        packet[3] = 0x00;
        packet[4] = opcode;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5), (ushort)parameterLength);
        packet[7] = status;
        packet[8] = sequence;
        payload.CopyTo(packet.AsSpan(9));
        packet[^1] = 0xEF;
        foreach (var chunk in packet.Chunk(7))
        {
            ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.JieLiNotification, chunk));
        }
    }
}
