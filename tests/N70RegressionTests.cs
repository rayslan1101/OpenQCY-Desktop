using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Tests;

/// <summary>
/// Replays the hardware transcript from docs/protocol-research.md against the
/// shared device client to make sure H3S support did not change N70 behavior.
/// </summary>
[TestClass]
public sealed class N70RegressionTests
{
    [TestMethod]
    public async Task N70TranscriptStillProducesTheSameState()
    {
        var device = new SimulatedN70();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.MeloBudsN70);
        var state = client.State;

        Assert.AreEqual(false, state.WearDetectionEnabled);
        Assert.AreEqual(QcyWearDetectionProtocol.WearingDetection, state.WearDetectionProtocol);
        Assert.AreEqual(QcyNoiseCancellationMode.Noisy, state.NoiseControl!.CancellationMode);
        Assert.AreEqual(false, state.GameModeEnabled);
        Assert.AreEqual(true, state.LdacEnabled);
        Assert.AreEqual(true, state.MultipointEnabled);
        Assert.AreEqual((byte?)4, state.PromptVolume);
        Assert.AreEqual((byte)15, state.PromptVolumeMaximum);
        Assert.AreEqual((ushort?)0xFFFF, state.AutoPowerOffMinutes);
    }

    [TestMethod]
    public async Task N70WritesUseTheValidatedFrames()
    {
        var device = new SimulatedN70();
        await using var client = await QcyDeviceClient.CreateAsync(device, QcyDeviceModels.MeloBudsN70);

        device.Sent.Clear();
        await client.SetNoiseModeAsync(QcyNoiseMode.NoiseCancellation, QcyNoiseCancellationMode.Adaptive);
        await client.SetWearDetectionAsync(true);

        Assert.AreEqual("FF051703010500", device.Sent[0]);
        Assert.AreEqual("FF052C03010101", device.Sent[1]);
    }
}

internal sealed class SimulatedN70 : IBluetoothDeviceConnection
{
    private readonly Dictionary<byte, byte[]> _state = new()
    {
        [0x2C] = Convert.FromHexString("000101"),
        [0x17] = Convert.FromHexString("010302"),
        [0x09] = [0x02],
        [0x10] = [0x00],
        [0x23] = [0x01],
        [0x24] = [0x01],
        [0x2A] = [0x01],
        [0x1D] = [0x04, 0x0F],
        [0x14] = Convert.FromHexString("FFFF0000"),
        [0x2F] = [80, 81, 60],
        [0x30] = [3, 0, 13, 3, 0, 13],
        [0x2B] = [0x03, 0x01, 0x04, 0x03],
    };

    public List<string> Sent { get; } = [];
    public string Name => "QCY MeloBuds N70";
    public ulong BluetoothAddress => 1;
    public bool IsConnected => true;

    public IReadOnlyCollection<GattCharacteristicInfo> Characteristics { get; } =
    [
        new(QcyUuids.Command, false, true, false),
        new(QcyUuids.Notification, true, false, true),
    ];

    public event EventHandler? Disconnected { add { } remove { } }
    public event EventHandler<GattValueChangedEventArgs>? ValueChanged;

    public Task<byte[]> ReadAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task SubscribeAsync(Guid characteristicUuid, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task WriteAsync(Guid characteristicUuid, ReadOnlyMemory<byte> value, CancellationToken cancellationToken = default)
    {
        var packet = value.ToArray();
        Sent.Add(Convert.ToHexString(packet));
        var command = QcyPacket.Parse(packet).Single();
        byte opcode;
        if (command.Opcode == 0xFE)
        {
            opcode = command.Parameters[0];
        }
        else
        {
            opcode = command.Opcode;
            _state[opcode] = opcode == 0x2C
                ? [(byte)(command.Parameters[0] == 0x01 ? 0x01 : 0x00), .. command.Parameters[1..]]
                : command.Parameters;
        }

        if (_state.TryGetValue(opcode, out var parameters))
        {
            var response = QcyPacket.Pack(opcode, parameters);
            _ = Task.Run(() => ValueChanged?.Invoke(this, new GattValueChangedEventArgs(QcyUuids.Notification, response)));
        }

        return Task.CompletedTask;
    }
}
