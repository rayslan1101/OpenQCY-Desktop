# QCY protocol research (MeloBuds N70 and H3S)

Status: **hardware validated for the core Windows control path**.

## Tested device

| Field | Result |
| --- | --- |
| Product | QCY MeloBuds N70 / HT18 |
| Advertised vendor ID | `23877` |
| QCY company ID | `0x521C` |
| Firmware | `L 3.0.13 · R 3.0.13` |
| Windows service | `0000A001-0000-1000-8000-00805F9B34FB` |
| Command / notification | `00001001` / `00001002` |
| Validation date | 2026-08-03 |

Bluetooth addresses are deliberately not recorded in this repository, logs, or telemetry. The application stores the last validated N70 addresses only in the user's local profile so it can reconnect without waiting for a new advertisement.

## Discovery result

The classic Windows audio pairing exposes the N70 audio and AVRCP endpoints, but not a directly reusable BLE configuration object. Active `BluetoothLEAdvertisementWatcher` scanning solved this: QCY manufacturer data advertises the product identity, battery state, and a separate control address. The app connects to that address and opens service `A001`.

The tested firmware exposed five characteristics:

| UUID suffix | Properties | Purpose |
| --- | --- | --- |
| `0007` | read | firmware version |
| `0008` | read, notify | battery state |
| `000D` | read, write | touch mappings |
| `1001` | write | framed commands |
| `1002` | read, notify | framed responses |

It did not expose legacy EQ characteristic `000B`. A `0x22` query still returned the ten-band parametric EQ state, so custom EQ is available through the command channel while direct preset switching remains capability-gated.

The desktop reconnect path now tries, in order: the last locally validated addresses, cached Windows instances of service `A001`, paired BLE N70 entries, and finally active manufacturer-data scanning. A dormant BLE control endpoint cannot be woken by software if it is not advertising; while disconnected, the app rescans every 30 seconds and captures the next advertisement caused by opening the case or removing a bud.

## Battery sources

Battery detection uses progressively less specific sources:

1. QCY manufacturer data: left, right, case, and charging flags.
2. Connected GATT characteristic `0008`: uncached read plus notifications.
3. Command query `0x2F` when `0008` is absent or unreadable.
4. Windows `System.Devices.BatteryLife`, when the Bluetooth audio endpoint exposes it. This is clearly marked as an aggregate estimate because it cannot distinguish the two buds and case.

The connected value is refreshed once a minute. A real QCY reading always replaces the aggregate Windows fallback.

## Packet framing

Commands use this form on characteristic `1001`:

```text
FF <body length> <opcode> <parameter length> <parameters...>
```

Requests use opcode `FE` with the queried opcode as the single parameter. Responses arrive on `1002` and may contain one or more opcode/length/parameter blocks.

## Redacted hardware transcript

These reads were reproduced on the tested N70:

| Purpose | TX | RX |
| --- | --- | --- |
| Wearing detection | `FF03FE012C` | `FF052C03000101` (off) |
| ANC | `FF03FE0117` | `FF051703010302` |
| Game mode | `FF03FE0109` | `FF03090102` (off) |
| Sleep mode | `FF03FE0110` | `FF03100100` (off) |
| LDAC | `FF03FE0123` | `FF03230101` (on) |
| Multipoint | `FF03FE0124` | `FF03240101` (on) |
| Wind detection | `FF03FE012A` | `FF032A0101` (on) |
| Prompt volume | `FF03FE011D` | `FF041D02040F` (4/15) |
| Auto power-off | `FF03FE0114` | `FF061404FFFF0000` (never) |

### N70 ANC scenes

Opcode `0x17` uses a three-byte state. The first byte selects ANC/transparency/normal; the remaining bytes select the ANC scene and its firmware parameter. The five scenes below were mapped on firmware 3.0.13:

| UI mode | Parameters | Framed write |
| --- | --- | --- |
| Adaptive | `01 05 00` | `FF051703010500` |
| Indoor | `01 01 02` | `FF051703010102` |
| Commuting | `01 02 02` | `FF051703010202` |
| Noisy | `01 03 02` | `FF051703010302` |
| Anti-wind | `01 04 00` | `FF051703010400` |

OpenQCY confirms all three bytes instead of accepting any `0x17` response as success. UI requests use a latest-selection-wins queue, preventing a delayed response from an earlier click from reverting a newer choice.

### Fix for automatic play/pause

N70 firmware 3.0.13 uses advanced wearing-detection opcode `0x2C`, not the older `0x06` toggle.

```text
Query:   FF 03 FE 01 2C
On:      FF 05 2C 03 01 01 01
Disable: FF 05 2C 03 02 01 01
Off RX:  FF 05 2C 03 00 01 01
```

The write preserves the music and ANC action bytes read from the device. The desktop UI was used to turn the feature on, read it back, turn it off, and read it back again. The final tested state was off, which prevents removal/insertion from automatically pausing or resuming playback.

## Implementation evidence and attribution

The C# implementation is independent. Public interoperability information was compared with:

- [Quicky protocol and product database](https://github.com/hui1601/Quicky)
- [HttpKiwi/OpenQCY](https://github.com/HttpKiwi/OpenQCY), MIT-licensed prior art
- [Microsoft Bluetooth LE advertisement watcher documentation](https://learn.microsoft.com/uwp/api/windows.devices.bluetooth.advertisement.bluetoothleadvertisementwatcher)

No official QCY source, firmware binary, account credential, or proprietary asset is included.

## Capture workflow for other firmware or models

If a variant does not match the validated capability set:

1. Capture only traffic from user-owned hardware and turn off unrelated Bluetooth devices.
2. Change one setting at a time from a known baseline in the official mobile app.
3. Redact addresses, phone names, tokens, and unrelated packets.
4. Repeat the action and verify the same request and response shape.
5. Add the redacted fixture and deterministic parser/encoder tests before enabling a write.

Firmware traffic remains deliberately out of scope.


---

# QCY H3S support

Status: **implemented from public interoperability data and covered by a simulated-firmware test suite; awaiting first hardware validation.**

## Identity

| Field | Value |
| --- | --- |
| Product | QCY H3S (over-ear ANC headphones) |
| Advertised vendor ID | `16764` (`0x417C`) |
| QCY company ID | `0x521C` |
| Chipset family | JieLi, legacy "ADV" dialect (`(vendorId & 0xF0) == 0x70`) |
| Windows service | `0000A002-0000-1000-8000-00805F9B34FB` |
| Command / notification | `00000001` / `00000002` |

The H3S does **not** expose the N70's `A001` service. OpenQCY now picks the service from the advertised vendor ID (A002 first for JieLi products, A001 for the N70) and falls back to the other one when the vendor ID is unknown.

## RCSP framing

```text
FE DC BA | flags | opcode | paramLen (BE16) | params | EF
command params:  [sequence, payload...]          flags C0
response params: [status, sequence, payload...]  flags bit 7 clear, status 0 = success
```

Notifications can split or join frames. `JieLiFrameAssembler` resynchronizes on the magic, waits for the full length and discards frames with a bad trailer.

## How QCY settings map onto the H3S

| Setting | RCSP path |
| --- | --- |
| Handshake | `0x03` GetTargetInfo `FF FF FF FF 00`, then `0xC0` time sync LTV `[05 07 epochBE32]` |
| Battery | `0xC1` GetADV mask `0x00000D21` → LTV type `0x00` `[left, right, box]` |
| Gestures, name, in-ear, sleep | `0xC1` GetADV mask `0xFFFFFFFF` → LTV types `0x02`, `0x01`, `0x08`, `0x0A` |
| Gesture write | `0xC0` SetADV LTV type `0x02` `[side, clicks, function]`, one write per gesture, `0x7F` = no action |
| ANC scene | QCY block `17 03 mode scene value` tunnelled through opcode `0xFF` |
| LDAC / dual connection / auto power-off | QCY blocks `0x23` / `0x24` / `0x14` tunnelled through `0xFF` |
| Reads of tunnelled settings | `0xFF` with `[FE 01 opcode]` |
| Equalizer read | `0x07` GetSysInfo `FF 00 00 00 10` → attribute `0x04` `[mode, 10 gains]` |
| Equalizer write | `0x08` SetSysInfo `FF 0C 04 mode gains×10`; presets send `0x7F` gains, custom mode `0xFF` sends signed tenths of a dB |

### H3S ANC scenes

The H3S numbers its noise-cancellation scenes differently from the N70, so the same UI choice produces different bytes:

| UI mode | N70 parameters | H3S parameters |
| --- | --- | --- |
| Adaptive | `01 05 00` | `01 05 00` |
| Indoor | `01 01 02` | `01 03 02` |
| Commuting | `01 02 02` | `01 02 02` |
| Noisy | `01 03 02` | `01 01 02` |
| Anti-wind | `01 04 00` | `01 04 00` |
| Transparency | `03 01 04` | `03 01 04` |
| Normal | `02 00 00` | `02 00 00` |

### H3S feature set

Following QCY's product database for vendor `16764`: five ANC scenes, transparency, ten-band EQ (32 Hz–16 kHz, ±8 dB) with seven presets (Spatial, Default, Pop, Bass boost, Rock, Soft, Classical), single/double/triple tap mapping on each side, LDAC, dual-device connection and auto power-off. Wear detection, game mode, sleep mode, wind detection and prompt volume are not offered by the H3S and are hidden in the UI.

The official app lists a fourth "touch four times" gesture, but legacy JL firmware has no ADV encoding for it, so OpenQCY does not offer it rather than guess.

## Confirmation rules

- A setting counts as applied only after a status-0 RCSP response, the returned state block, or a read-back that shows the new value.
- A non-zero RCSP status fails the command immediately; a read-back that still shows the old value is reported as a rejection.
- The equalizer is re-read after every write and compared with the requested mode and curve.

## Validating on real hardware

Run the diagnostic probe with the headphones powered on and in pairing range:

```powershell
dotnet run --project Diagnostics/OpenQCY.Probe -- --h3s
```

It prints the model, firmware, battery, ANC scene, gestures, LDAC, multipoint, auto power-off, equalizer and the full TX/RX trace. Please attach that output (with addresses redacted) to a protocol-capture issue if anything differs.

Sources compared: [Quicky product database and JieLi RCSP notes](https://github.com/hui1601/Quicky).
