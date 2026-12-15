using System.Buffers.Binary;
using System.Text;
using OpenQCY_Desktop.Bluetooth;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Device;

/// <summary>
/// Owns one connected QCY control session. Two transports are supported:
/// the standard QCY A001 command channel (MeloBuds N70) and JieLi RCSP on A002
/// (QCY H3S). Both are normalized into QCY opcode/parameter blocks, so state
/// parsing, write confirmation and capability detection are shared.
/// </summary>
public sealed class QcyDeviceClient : IAsyncDisposable
{
    private static readonly TimeSpan StandardResponseTimeout = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan JieLiResponseTimeout = TimeSpan.FromSeconds(3);

    // Keys above 0xFF identify raw RCSP opcodes instead of QCY opcodes.
    private const int RcspKey = 0x1000;

    private readonly IBluetoothDeviceConnection _connection;
    private readonly QcyDeviceModel _model;
    private readonly bool _isJieLi;
    private readonly JieLiFrameAssembler _assembler = new();
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly Dictionary<int, TaskCompletionSource<byte[]?>> _pendingResponses = [];
    private readonly Dictionary<byte, JieLiPending> _jieLiPending = [];
    private byte _jieLiSequence;
    private bool _disposed;

    private sealed record JieLiPending(byte? AckOpcode, byte[] AckParameters, int ExpectedKey);

    private QcyDeviceClient(IBluetoothDeviceConnection connection, QcyDeviceModel model)
    {
        _connection = connection;
        _model = model;
        _isJieLi = model.IsJieLi;
        State = new QcyDeviceState
        {
            Model = model,
            IsConnected = connection.IsConnected,
            DeviceName = string.IsNullOrWhiteSpace(connection.Name) || connection.Name == "QCY device"
                ? model.DisplayName
                : connection.Name,
        };

        _connection.ValueChanged += Connection_ValueChanged;
        _connection.Disconnected += Connection_Disconnected;
    }

    public QcyDeviceState State { get; private set; }

    public QcyDeviceModel Model => _model;

    public event EventHandler<QcyDeviceState>? StateChanged;
    public event EventHandler<string>? ProtocolTrace;

    private TimeSpan ResponseTimeout => _isJieLi ? JieLiResponseTimeout : StandardResponseTimeout;

    public static async Task<QcyDeviceClient> CreateAsync(
        IBluetoothDeviceConnection connection,
        CancellationToken cancellationToken = default) =>
        await CreateAsync(connection, null, cancellationToken);

    public static async Task<QcyDeviceClient> CreateAsync(
        IBluetoothDeviceConnection connection,
        QcyDeviceModel? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        model ??= InferModel(connection);
        var client = new QcyDeviceClient(connection, model);
        try
        {
            await client.InitializeAsync(cancellationToken);
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public static QcyDeviceModel InferModel(IBluetoothDeviceConnection connection)
    {
        var byName = QcyDeviceModels.FromName(connection.Name);
        if (byName is not null)
        {
            return byName;
        }

        return connection.Characteristics.Any(info => info.Uuid == QcyUuids.JieLiCommand) &&
            !connection.Characteristics.Any(info => info.Uuid == QcyUuids.Command)
            ? QcyDeviceModels.H3S
            : QcyDeviceModels.MeloBudsN70;
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_isJieLi)
        {
            await RefreshJieLiAsync(cancellationToken);
            return;
        }

        await ReadDirectCharacteristicsAsync(cancellationToken);
        await QueryAsync(0x2C, cancellationToken);
        if (State.WearDetectionProtocol == QcyWearDetectionProtocol.Unknown)
        {
            await QueryAsync(0x06, cancellationToken);
        }

        foreach (var opcode in new byte[]
        {
            0x17, 0x09, 0x10, 0x23, 0x24, 0x2A, 0x1D, 0x14,
        })
        {
            await QueryAsync(opcode, cancellationToken);
        }

        if (State.Battery.Left is null)
        {
            await QueryAsync(0x2F, cancellationToken);
        }

        if (State.FirmwareVersion is null)
        {
            await QueryAsync(0x30, cancellationToken);
        }

        if (!_connection.Characteristics.Any(info => info.Uuid == QcyUuids.Equalizer))
        {
            await QueryAsync(0x22, cancellationToken);
        }

        if (State.KeyFunctions.Count == 0)
        {
            await QueryAsync(0x2B, cancellationToken);
        }
    }

    public async Task SetWearDetectionAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        var state = State;

        if (_isJieLi && state.WearDetectionProtocol == QcyWearDetectionProtocol.Legacy)
        {
            await WriteAndConfirmAsync(QcyCommands.InEarDetectionOpcode, [enabled ? (byte)0x01 : (byte)0x02], cancellationToken);
            return;
        }

        if (state.WearDetectionProtocol == QcyWearDetectionProtocol.WearingDetection &&
            state.WearingDetection is not null)
        {
            await WritePacketAndConfirmAsync(
                QcyCommands.WearingDetectionOpcode,
                QcyCommands.SetWearingDetection(enabled, state.WearingDetection),
                cancellationToken);
        }
        else if (state.WearDetectionProtocol == QcyWearDetectionProtocol.Legacy)
        {
            await WritePacketAndConfirmAsync(
                QcyCommands.InEarDetectionOpcode,
                QcyCommands.SetInEarDetection(enabled),
                cancellationToken);
        }
        else
        {
            throw new NotSupportedException(
                $"The {_model.ShortName} did not confirm a compatible wear-detection command on this connection.");
        }
    }

    public async Task SetNoiseModeAsync(
        QcyNoiseMode mode,
        QcyNoiseCancellationMode cancellationMode = QcyNoiseCancellationMode.Adaptive,
        CancellationToken cancellationToken = default)
    {
        var expected = QcyNoiseControlState.Create(mode, cancellationMode, _model);
        var response = await SendSettingAsync(0x17, expected.ToParameters(), cancellationToken);
        var confirmed = response is null ? null : QcyNoiseControlState.Parse(response, _model);
        if (confirmed != expected)
        {
            response = await QueryAsync(0x17, cancellationToken);
            confirmed = response is null ? null : QcyNoiseControlState.Parse(response, _model);
        }

        if (_isJieLi && confirmed is null && State.NoiseControl == expected)
        {
            // Legacy JL firmware acknowledged the tunnelled write but does not
            // answer 0x17 reads; the acknowledged state is already applied.
            return;
        }

        if (confirmed != expected)
        {
            throw new InvalidOperationException(
                $"The {_model.ShortName} reported {FormatNoiseState(confirmed)}, but the app requested {FormatNoiseState(expected)}.");
        }
    }

    public Task SetGameModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndConfirmAsync(0x09, Toggle(enabled), cancellationToken);

    public Task SetSleepModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndConfirmAsync(0x10, Toggle(enabled), cancellationToken);

    public Task SetLdacAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndConfirmAsync(0x23, Toggle(enabled), cancellationToken);

    public Task SetMultipointAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndConfirmAsync(0x24, Toggle(enabled), cancellationToken);

    public Task SetWindDetectionAsync(bool enabled, CancellationToken cancellationToken = default) =>
        WriteAndConfirmAsync(0x2A, Toggle(enabled), cancellationToken);

    public Task SetPromptVolumeAsync(double percentage, CancellationToken cancellationToken = default)
    {
        var maximum = State.PromptVolumeMaximum;
        var value = (byte)Math.Clamp((int)Math.Round(percentage / 100 * maximum), 0, maximum);
        return WriteAndConfirmAsync(0x1D, [value], cancellationToken);
    }

    public Task SetAutoPowerOffAsync(ushort minutes, CancellationToken cancellationToken = default)
    {
        var parameters = new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(parameters, minutes);
        return WriteAndConfirmAsync(0x14, parameters, cancellationToken);
    }

    public async Task SetEqualizerPresetAsync(byte presetIndex, CancellationToken cancellationToken = default)
    {
        if (_isJieLi)
        {
            await WriteJieLiEqualizerAsync(presetIndex, null, cancellationToken);
            return;
        }

        await _connection.WriteAsync(QcyUuids.Equalizer, QcyCommands.SetEqualizerPreset(presetIndex), cancellationToken);
        await QueryAsync(0x22, cancellationToken);
    }

    public async Task SetCustomEqualizerAsync(
        IReadOnlyList<double> gains,
        CancellationToken cancellationToken = default)
    {
        if (_isJieLi)
        {
            await WriteJieLiEqualizerAsync(JieLiRcsp.CustomEqualizerMode, gains, cancellationToken);
            return;
        }

        await WritePacketAndConfirmAsync(0x22, QcyCommands.BuildCustomEqualizer(gains), cancellationToken);
    }

    public async Task SetKeyFunctionsAsync(
        IReadOnlyDictionary<byte, byte> mappings,
        CancellationToken cancellationToken = default)
    {
        if (!_isJieLi)
        {
            await _connection.WriteAsync(QcyUuids.KeyFunctions, QcyCommands.SetKeyFunctions(mappings), cancellationToken);
            await ReadKeyFunctionsAsync(cancellationToken);
            return;
        }

        var supported = mappings
            .Where(pair => JieLiRcsp.KeyIdToSideClicks(pair.Key) is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var changed = supported
            .Where(pair => !State.KeyFunctions.TryGetValue(pair.Key, out var current) || current != pair.Value)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        if (changed.Count == 0)
        {
            return;
        }

        foreach (var write in JieLiRcsp.RouteSetting(0x2B, QcyCommands.SetKeyFunctions(changed)))
        {
            var response = await SendJieLiAsync(write, null, [], RcspKey | write.Opcode, cancellationToken);
            if (response is null)
            {
                throw new InvalidOperationException($"The {_model.ShortName} did not acknowledge the gesture change.");
            }
        }

        await QueryAsync(0x2B, cancellationToken);
        var mismatched = changed.Where(pair =>
            !State.KeyFunctions.TryGetValue(pair.Key, out var value) || value != pair.Value).ToArray();
        if (mismatched.Length > 0)
        {
            throw new InvalidOperationException(
                $"The {_model.ShortName} did not report the requested gestures after the change.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection.ValueChanged -= Connection_ValueChanged;
        _connection.Disconnected -= Connection_Disconnected;
        lock (_stateLock)
        {
            foreach (var pending in _pendingResponses.Values)
            {
                pending.TrySetCanceled();
            }

            _pendingResponses.Clear();
            _jieLiPending.Clear();
        }

        _commandLock.Dispose();
        await _connection.DisposeAsync();
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_isJieLi)
        {
            RequireCharacteristic(QcyUuids.JieLiCommand, canWrite: true);
            RequireCharacteristic(QcyUuids.JieLiNotification, canNotify: true);
            await _connection.SubscribeAsync(QcyUuids.JieLiNotification, cancellationToken);

            // Same handshake as the official app: target info, clock sync, then reads.
            await SendJieLiAsync(
                new JieLiWrite(JieLiRcsp.GetTargetInfoOpcode, JieLiRcsp.GetTargetInfo()),
                null,
                [],
                RcspKey | JieLiRcsp.GetTargetInfoOpcode,
                cancellationToken);
            await SendJieLiAsync(
                new JieLiWrite(JieLiRcsp.SetAdvOpcode, JieLiRcsp.TimeSync(DateTimeOffset.UtcNow)),
                null,
                [],
                RcspKey | JieLiRcsp.SetAdvOpcode,
                cancellationToken);
            await RefreshAsync(cancellationToken);
            return;
        }

        RequireCharacteristic(QcyUuids.Command, canWrite: true);
        RequireCharacteristic(QcyUuids.Notification, canNotify: true);
        await _connection.SubscribeAsync(QcyUuids.Notification, cancellationToken);
        if (_connection.Characteristics.Any(info => info.Uuid == QcyUuids.Battery && info.CanNotify))
        {
            await _connection.SubscribeAsync(QcyUuids.Battery, cancellationToken);
        }

        await RefreshAsync(cancellationToken);
    }

    private async Task RefreshJieLiAsync(CancellationToken cancellationToken)
    {
        await QueryAsync(0x2F, cancellationToken);
        await QueryAsync(0x2B, cancellationToken);

        var opcodes = new List<byte> { 0x17 };
        if (_model.SupportsLdac)
        {
            opcodes.Add(0x23);
        }

        if (_model.SupportsMultipoint)
        {
            opcodes.Add(0x24);
        }

        if (_model.SupportsAutoPowerOff)
        {
            opcodes.Add(0x14);
        }

        if (_model.SupportsPromptVolume)
        {
            opcodes.Add(0x1D);
        }

        if (_model.SupportsWindDetection)
        {
            opcodes.Add(0x2A);
        }

        foreach (var opcode in opcodes)
        {
            await QueryAsync(opcode, cancellationToken);
        }

        if (State.FirmwareVersion is null)
        {
            await QueryAsync(0x30, cancellationToken);
        }

        await ReadJieLiEqualizerAsync(cancellationToken);
    }

    private async Task ReadDirectCharacteristicsAsync(CancellationToken cancellationToken)
    {
        await RefreshBatteryAsync(cancellationToken);

        var version = await TryReadAsync(QcyUuids.FirmwareVersion, cancellationToken);
        if (version is { Length: >= 3 })
        {
            UpdateState(state => state with { FirmwareVersion = FormatVersion(version) });
        }

        await ReadKeyFunctionsAsync(cancellationToken);

        var equalizer = await TryReadAsync(QcyUuids.Equalizer, cancellationToken);
        if (equalizer is { Length: > 0 })
        {
            UpdateState(state => state with { EqualizerPreset = equalizer[0] });
        }
    }

    public async Task RefreshBatteryAsync(CancellationToken cancellationToken = default)
    {
        if (_isJieLi)
        {
            await QueryAsync(0x2F, cancellationToken);
            return;
        }

        var battery = await TryReadAsync(QcyUuids.Battery, cancellationToken);
        if (battery is { Length: >= 2 })
        {
            UpdateState(state => state with { Battery = ParseBattery(battery) });
            return;
        }

        await QueryAsync(0x2F, cancellationToken);
    }

    private async Task ReadKeyFunctionsAsync(CancellationToken cancellationToken)
    {
        var keyFunctions = await TryReadAsync(QcyUuids.KeyFunctions, cancellationToken);
        if (keyFunctions is not null)
        {
            UpdateState(state => state with
            {
                KeyFunctions = QcyCommands.ParseKeyFunctions(keyFunctions),
                KeyFunctionsConfirmed = true,
            });
        }
    }

    private async Task ReadJieLiEqualizerAsync(CancellationToken cancellationToken)
    {
        var response = await SendJieLiAsync(
            new JieLiWrite(JieLiRcsp.GetSysInfoOpcode, JieLiRcsp.GetEqualizer()),
            null,
            [],
            JieLiRcsp.EqualizerOpcode,
            cancellationToken);
        if (response is null)
        {
            Trace("equalizer read: no response");
        }
    }

    private async Task WriteJieLiEqualizerAsync(
        byte mode,
        IReadOnlyList<double>? gains,
        CancellationToken cancellationToken)
    {
        var ack = await SendJieLiAsync(
            new JieLiWrite(JieLiRcsp.SetSysInfoOpcode, JieLiRcsp.SetEqualizer(mode, gains)),
            null,
            [],
            RcspKey | JieLiRcsp.SetSysInfoOpcode,
            cancellationToken);
        if (ack is null)
        {
            throw new InvalidOperationException($"The {_model.ShortName} did not acknowledge the equalizer change.");
        }

        UpdateState(state => state with { EqualizerChannelConfirmed = true });
        await ReadJieLiEqualizerAsync(cancellationToken);
        if (State.EqualizerPreset is { } current && current != mode)
        {
            throw new InvalidOperationException(
                $"The {_model.ShortName} reported equalizer mode {current}, but the app requested {mode}.");
        }

        if (gains is not null && State.EqualizerGains.Count == 10)
        {
            var mismatch = gains.Zip(State.EqualizerGains).Any(pair => Math.Abs(Math.Round(pair.First, 1) - pair.Second) > 0.15);
            if (mismatch)
            {
                throw new InvalidOperationException($"The {_model.ShortName} reported a different equalizer curve.");
            }
        }
    }

    private async Task<byte[]?> TryReadAsync(Guid characteristic, CancellationToken cancellationToken)
    {
        if (!_connection.Characteristics.Any(info => info.Uuid == characteristic && info.CanRead))
        {
            return null;
        }

        try
        {
            return await _connection.ReadAsync(characteristic, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace($"read {ShortUuid(characteristic)} failed: {exception.Message}");
            return null;
        }
    }

    private async Task<byte[]?> QueryAsync(byte opcode, CancellationToken cancellationToken)
    {
        byte[]? response;
        if (!_isJieLi)
        {
            response = await SendStandardAsync(opcode, QcyCommands.Request(opcode), cancellationToken);
        }
        else if (JieLiRcsp.IsAdvReadable(opcode))
        {
            var mask = opcode == 0x2F ? JieLiRcsp.AdvMaskBattery : JieLiRcsp.AdvMaskAll;
            response = await SendJieLiAsync(
                new JieLiWrite(JieLiRcsp.GetAdvOpcode, JieLiRcsp.GetAdvInfo(mask)),
                null,
                [],
                RcspKey | JieLiRcsp.GetAdvOpcode,
                cancellationToken);
        }
        else
        {
            response = await SendJieLiAsync(
                new JieLiWrite(JieLiRcsp.CustomCommandOpcode, JieLiRcsp.QcyRequest(opcode)),
                null,
                [],
                opcode,
                cancellationToken);
        }

        if (response is null)
        {
            Trace($"query 0x{opcode:X2}: no response");
        }

        return response;
    }

    private Task<byte[]?> SendSettingAsync(byte opcode, byte[] parameters, CancellationToken cancellationToken)
    {
        if (!_isJieLi)
        {
            return SendStandardAsync(opcode, QcyPacket.Pack(opcode, parameters), cancellationToken);
        }

        var writes = JieLiRcsp.RouteSetting(opcode, parameters);
        if (writes.Count != 1)
        {
            throw new NotSupportedException($"Setting 0x{opcode:X2} cannot be sent to the {_model.ShortName}.");
        }

        return SendJieLiAsync(writes[0], opcode, parameters, opcode, cancellationToken);
    }

    private async Task WriteAndConfirmAsync(byte opcode, byte[] parameters, CancellationToken cancellationToken)
    {
        var response = await SendSettingAsync(opcode, parameters, cancellationToken);
        if (response is null)
        {
            response = await QueryAsync(opcode, cancellationToken);

            // On JL firmware a missing acknowledgement can mean the command was
            // rejected, so a read-back only counts when it shows the new value.
            if (_isJieLi && response is not null && !response.AsSpan().StartsWith(parameters))
            {
                throw new InvalidOperationException(
                    $"The {_model.ShortName} rejected command 0x{opcode:X2}; it still reports {Convert.ToHexString(response)}.");
            }
        }

        if (response is null)
        {
            throw new InvalidOperationException(
                $"The {_model.ShortName} did not confirm command 0x{opcode:X2}; the change was not considered applied.");
        }
    }

    private Task WritePacketAndConfirmAsync(byte opcode, byte[] packet, CancellationToken cancellationToken)
    {
        var parameters = QcyPacket.Parse(packet).FirstOrDefault()?.Parameters ?? [];
        return WriteAndConfirmAsync(opcode, parameters, cancellationToken);
    }

    private Task<byte[]?> SendStandardAsync(byte expectedOpcode, byte[] packet, CancellationToken cancellationToken) =>
        SendAndAwaitAsync(
            expectedOpcode,
            async token =>
            {
                Trace($"tx {Convert.ToHexString(packet)}");
                await _connection.WriteAsync(QcyUuids.Command, packet, token);
            },
            null,
            cancellationToken);

    private Task<byte[]?> SendJieLiAsync(
        JieLiWrite write,
        byte? ackOpcode,
        byte[] ackParameters,
        int expectedKey,
        CancellationToken cancellationToken)
    {
        byte sequence = 0;
        return SendAndAwaitAsync(
            expectedKey,
            async token =>
            {
                byte[] packet;
                lock (_stateLock)
                {
                    sequence = _jieLiSequence++;
                    _jieLiPending[sequence] = new JieLiPending(ackOpcode, ackParameters, expectedKey);
                    packet = JieLiRcsp.BuildPacket(write.Opcode, sequence, write.Payload);
                }

                Trace($"tx {Convert.ToHexString(packet)}");
                await _connection.WriteAsync(QcyUuids.JieLiCommand, packet, token);
            },
            () =>
            {
                lock (_stateLock)
                {
                    _jieLiPending.Remove(sequence);
                }
            },
            cancellationToken);
    }

    private async Task<byte[]?> SendAndAwaitAsync(
        int expectedKey,
        Func<CancellationToken, Task> send,
        Action? cleanup,
        CancellationToken cancellationToken)
    {
        await _commandLock.WaitAsync(cancellationToken);
        try
        {
            var completion = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_stateLock)
            {
                _pendingResponses[expectedKey] = completion;
            }

            await send(cancellationToken);

            try
            {
                return await completion.Task.WaitAsync(ResponseTimeout, cancellationToken);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _pendingResponses.Remove(expectedKey);
            }

            cleanup?.Invoke();
            _commandLock.Release();
        }
    }

    private void Connection_ValueChanged(object? sender, GattValueChangedEventArgs eventArgs)
    {
        if (_isJieLi)
        {
            if (eventArgs.CharacteristicUuid == QcyUuids.JieLiNotification)
            {
                Trace($"rx {Convert.ToHexString(eventArgs.Value)}");
                foreach (var frame in _assembler.Push(eventArgs.Value))
                {
                    ProcessJieLiFrame(frame);
                }
            }

            return;
        }

        if (eventArgs.CharacteristicUuid == QcyUuids.Battery)
        {
            if (eventArgs.Value.Length >= 2)
            {
                UpdateState(state => state with { Battery = ParseBattery(eventArgs.Value) });
            }

            return;
        }

        if (eventArgs.CharacteristicUuid != QcyUuids.Notification)
        {
            return;
        }

        Trace($"rx {Convert.ToHexString(eventArgs.Value)}");
        foreach (var command in QcyPacket.Parse(eventArgs.Value))
        {
            ApplyAndComplete(command);
        }
    }

    private void ProcessJieLiFrame(JieLiFrame frame)
    {
        JieLiPending? pending = null;
        if (frame.IsResponse && frame.Sequence is { } sequence)
        {
            lock (_stateLock)
            {
                if (_jieLiPending.Remove(sequence, out var value))
                {
                    pending = value;
                }
            }

            if (frame.Status is not 0)
            {
                Trace($"rcsp 0x{frame.Opcode:X2} rejected with status {frame.Status}");
                if (pending is not null)
                {
                    Complete(pending.ExpectedKey, null);
                }

                return;
            }
        }

        var payload = frame.Payload;
        var produced = false;
        switch (frame.Opcode)
        {
            case JieLiRcsp.CustomCommandOpcode:
                var block = JieLiRcsp.ParseQcyBlock(payload);
                if (block is not null && block.Opcode != 0xFE)
                {
                    ApplyAndComplete(block);
                    produced = true;
                }

                break;
            case JieLiRcsp.GetAdvOpcode:
            case JieLiRcsp.AdvNotifyOpcode:
                foreach (var command in JieLiRcsp.ParseAdvInfo(payload))
                {
                    ApplyAndComplete(command);
                    produced = true;
                }

                break;
            case JieLiRcsp.GetSysInfoOpcode:
                var equalizer = JieLiRcsp.ParseEqualizer(payload);
                if (equalizer is { } value)
                {
                    UpdateState(state => state with
                    {
                        EqualizerPreset = value.Mode,
                        EqualizerGains = value.Gains.Length >= 10 ? value.Gains[..10] : state.EqualizerGains,
                        EqualizerChannelConfirmed = true,
                    });
                    Complete(JieLiRcsp.EqualizerOpcode, payload);
                    produced = true;
                }

                break;
            case JieLiRcsp.GetTargetInfoOpcode:
                var version = JieLiRcsp.ParseTargetVersion(payload);
                if (version is not null)
                {
                    UpdateState(state => state.FirmwareVersion is null ? state with { FirmwareVersion = version } : state);
                }

                break;
        }

        // A status-0 response without its own state block is the firmware's
        // acknowledgement: apply the parameters that were accepted.
        if (pending?.AckOpcode is { } ackOpcode && !produced)
        {
            ApplyAndComplete(new QcyCommand(ackOpcode, pending.AckParameters));
        }

        if (frame.IsResponse)
        {
            Complete(RcspKey | frame.Opcode, payload);
            if (pending is not null && pending.ExpectedKey >= RcspKey)
            {
                Complete(pending.ExpectedKey, payload);
            }
        }
    }

    private void ApplyAndComplete(QcyCommand command)
    {
        ApplyCommand(command);
        Complete(command.Opcode, command.Parameters);
    }

    private void Complete(int key, byte[]? value)
    {
        TaskCompletionSource<byte[]?>? completion;
        lock (_stateLock)
        {
            _pendingResponses.TryGetValue(key, out completion);
        }

        completion?.TrySetResult(value);
    }

    private void Connection_Disconnected(object? sender, EventArgs eventArgs)
    {
        UpdateState(state => state with { IsConnected = false });
        _assembler.Reset();
        lock (_stateLock)
        {
            foreach (var pending in _pendingResponses.Values)
            {
                pending.TrySetException(new InvalidOperationException($"The {_model.ShortName} disconnected during the command."));
            }
        }
    }

    private void ApplyCommand(QcyCommand command)
    {
        var parameters = command.Parameters;
        switch (command.Opcode)
        {
            case 0x06 when parameters.Length >= 1:
                UpdateState(state => state.WearDetectionProtocol == QcyWearDetectionProtocol.WearingDetection
                    ? state
                    : state with
                    {
                        WearDetectionEnabled = parameters[0] == 0x01,
                        WearDetectionProtocol = QcyWearDetectionProtocol.Legacy,
                    });
                break;
            case 0x2C:
                var wearing = QcyWearingDetection.Parse(parameters);
                if (wearing is not null)
                {
                    UpdateState(state => state with
                    {
                        WearDetectionEnabled = wearing.Enabled,
                        WearDetectionProtocol = QcyWearDetectionProtocol.WearingDetection,
                        WearingDetection = wearing,
                    });
                }
                break;
            case 0x17 when parameters.Length >= 3:
                var noiseControl = QcyNoiseControlState.Parse(parameters, _model);
                if (noiseControl is not null)
                {
                    UpdateState(state => state with { NoiseControl = noiseControl });
                }
                break;
            case JieLiRcsp.AdvNoiseModeOpcode when parameters.Length >= 1:
                // The ADV register only knows off/ANC/transparency. Use it when the
                // firmware does not answer the richer 0x17 scene read.
                var advMode = parameters[0] switch
                {
                    0x01 => QcyNoiseMode.NoiseCancellation,
                    0x02 => QcyNoiseMode.Transparency,
                    _ => QcyNoiseMode.Normal,
                };
                UpdateState(state => state.NoiseControl is not null && state.NoiseControl.Mode == advMode
                    ? state
                    : state with { NoiseControl = new QcyNoiseControlState(advMode, null, 0x00, 0x00) });
                break;
            case 0x09 when parameters.Length >= 1:
                UpdateState(state => state with { GameModeEnabled = parameters[0] == 0x01 });
                break;
            case 0x10 when parameters.Length >= 1:
                UpdateState(state => state with { SleepModeEnabled = parameters[0] == 0x01 });
                break;
            case 0x23 when parameters.Length >= 1:
                UpdateState(state => state with { LdacEnabled = parameters[0] == 0x01 });
                break;
            case 0x24 when parameters.Length >= 1:
                UpdateState(state => state with { MultipointEnabled = parameters[0] == 0x01 });
                break;
            case 0x2A when parameters.Length >= 1:
                UpdateState(state => state with { WindDetectionEnabled = parameters[0] == 0x01 });
                break;
            case 0x1D when parameters.Length >= 1:
                UpdateState(state => state with
                {
                    PromptVolume = parameters[0],
                    PromptVolumeMaximum = parameters.Length >= 2 && parameters[1] > 0
                        ? parameters[1]
                        : state.PromptVolumeMaximum,
                });
                break;
            case 0x14 when parameters.Length >= 2:
                UpdateState(state => state with
                {
                    AutoPowerOffMinutes = BinaryPrimitives.ReadUInt16LittleEndian(parameters),
                });
                break;
            case 0x2F when parameters.Length >= 2:
                UpdateState(state => state with { Battery = ParseBattery(parameters) });
                break;
            case 0x30 when parameters.Length >= 3:
                UpdateState(state => state with { FirmwareVersion = FormatVersion(parameters) });
                break;
            case 0x18 when parameters.Length >= 1:
                var name = Encoding.UTF8.GetString(parameters).Trim('\0', ' ');
                if (!string.IsNullOrWhiteSpace(name))
                {
                    UpdateState(state => state with { DeviceName = name });
                }
                break;
            case 0x22:
                var equalizer = QcyEqualizerState.ParseV2(parameters);
                if (equalizer is not null)
                {
                    UpdateState(state => state with
                    {
                        EqualizerPreset = equalizer.PresetIndex,
                        EqualizerGains = equalizer.Bands.Select(band => band.Gain).ToArray(),
                        EqualizerChannelConfirmed = true,
                    });
                }
                break;
            case 0x2B when parameters.Length >= 2:
                UpdateState(state => state with
                {
                    KeyFunctions = MergeKeyFunctions(state.KeyFunctions, QcyCommands.ParseKeyFunctions(parameters)),
                    KeyFunctionsConfirmed = true,
                });
                break;
        }

        if (command.Opcode < 0xA0)
        {
            UpdateState(state => state.ConfirmedOpcodes.Contains(command.Opcode)
                ? state
                : state with { ConfirmedOpcodes = new HashSet<byte>(state.ConfirmedOpcodes) { command.Opcode } });
        }
    }

    private IReadOnlyDictionary<byte, byte> MergeKeyFunctions(
        IReadOnlyDictionary<byte, byte> current,
        IReadOnlyDictionary<byte, byte> update)
    {
        if (!_isJieLi)
        {
            return update;
        }

        // JL reports and acknowledges gestures one triplet at a time.
        var merged = new Dictionary<byte, byte>(current);
        foreach (var pair in update)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    private void RequireCharacteristic(Guid uuid, bool canWrite = false, bool canNotify = false)
    {
        var characteristic = _connection.Characteristics.FirstOrDefault(info => info.Uuid == uuid);
        if (characteristic is null || (canWrite && !characteristic.CanWrite) || (canNotify && !characteristic.CanNotify))
        {
            throw new NotSupportedException($"Required QCY channel {uuid:D} is unavailable.");
        }
    }

    private void UpdateState(Func<QcyDeviceState, QcyDeviceState> update)
    {
        QcyDeviceState state;
        lock (_stateLock)
        {
            var updated = update(State);
            if (ReferenceEquals(updated, State))
            {
                return;
            }

            State = updated;
            state = State;
        }

        StateChanged?.Invoke(this, state);
    }

    private void Trace(string message) => ProtocolTrace?.Invoke(this, message);

    private static byte[] Toggle(bool enabled) => [enabled ? (byte)0x01 : (byte)0x02];

    private static QcyBatteryState ParseBattery(ReadOnlySpan<byte> parameters)
    {
        static byte Level(byte value) => (byte)Math.Min(value & 0x7F, 100);
        var left = parameters.Length > 0 ? Level(parameters[0]) : (byte?)null;
        var right = parameters.Length > 1 ? Level(parameters[1]) : (byte?)null;
        var deviceCase = parameters.Length > 2 && (parameters[2] & 0x7F) > 0
            ? Level(parameters[2])
            : (byte?)null;
        return new QcyBatteryState(
            left,
            right,
            deviceCase,
            parameters.Length > 0 && (parameters[0] & 0x80) != 0,
            parameters.Length > 1 && (parameters[1] & 0x80) != 0,
            parameters.Length > 2 && (parameters[2] & 0x80) != 0);
    }

    private static string FormatNoiseState(QcyNoiseControlState? state) =>
        state is null
            ? "an unknown state"
            : Convert.ToHexString(state.ToParameters());

    private static string FormatVersion(ReadOnlySpan<byte> value) =>
        value.Length >= 6
            ? $"L {value[0]}.{value[1]}.{value[2]} · R {value[3]}.{value[4]}.{value[5]}"
            : $"{value[0]}.{value[1]}.{value[2]}";

    private static string ShortUuid(Guid uuid) => uuid.ToString("D")[4..8];
}
