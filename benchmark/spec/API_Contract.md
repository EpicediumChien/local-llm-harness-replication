# IMU Core Logic — Public API Contract (FR1–FR5)

**Version**: v1.1 (2026-10-18)
**Audience**: LLM-facing. Given verbatim, and identically, to **both** experimental branches: direct generation (vibe coding) and test-first. It is sent together with `IMU_Requirements_Specification.md` (whose FR1–FR5 this library implements); the test-first branch additionally receives the public tests.
**Purpose**: Fixes the type and member names that the grading tests compile against. It also resolves every ambiguity in FR1–FR5, so that grading depends on correctness rather than on interpretation. It contains no test cases.

---

## 1. What you must deliver

- C# source files (`.cs`) for one class library named **`Imu.Core`**. All public types go in namespace `Imu.Core`.
- The project file is **provided by the harness**; do not write one. Its settings are:

  | Setting | Value | Consequence for your code |
  |---|---|---|
  | `TargetFramework` | `net10.0` | Any C# 14 / .NET 10 feature is allowed |
  | `ImplicitUsings` | **disabled** | Write every `using` you need yourself (e.g. `using System;` for `Action`/`Math`, `using System.Collections.Generic;` for `Queue`/`List`) |
  | `Nullable` | enabled | Nullable warnings do not fail the build |
  | Packages | none | Use only the .NET base class library |

- The library must not depend on serial ports, UI, files, the network, threads or the system clock. All five requirements are pure logic.
- Public members must match §2 **exactly**: names, parameter types, parameter names, return types, `static`/`sealed`, and default values. You may add private or internal members, but no extra public ones.

---

## 2. Required public API

```csharp
namespace Imu.Core;

// FR2
public enum PacketType { Acceleration, Gyroscope, Angle, Unknown }

// FR3 output
public readonly record struct Vector3D(double X, double Y, double Z);

// FR1
public static class PacketValidator
{
    public static bool IsValidChecksum(byte[] packet);
}

// FR2
public static class PacketClassifier
{
    public static PacketType Classify(byte typeCode);
}

// FR3
public static class SensorConverter
{
    public static Vector3D Convert(byte[] payload, PacketType type);
}

// FR4
public sealed class PacketAssembler
{
    public event Action<byte[]>? PacketReceived;
    public void Feed(byte[] data);
}

// FR5
public sealed class StationaryDetector
{
    public StationaryDetector(int windowSize,
                              double gyroThreshold = 2.0,
                              double gravityReference = 1.0,
                              double accelTolerance = 0.05);
    public void AddSample(Vector3D accel, Vector3D gyro);
    public bool IsStationary { get; }
}
```

How callers use it:
- The constructor is called **positionally** (`new StationaryDetector(10)`) and with **named arguments** (`gyroThreshold:`, `gravityReference:`, `accelTolerance:`), so the parameter names are part of the contract.
- Subscribers attach a lambda that takes the packet: `assembler.PacketReceived += p => …`.

---

## 3. Protocol reference (Yahboom IMU, as used by FR1–FR5)

| Item | Value |
|---|---|
| Packet length | 11 bytes |
| Byte 0 | Header `0x55` |
| Byte 1 | Type code |
| Bytes 2–7 | Payload `xL, xH, yL, yH, zL, zH`: three little-endian 16-bit values |
| Bytes 8–9 | Not used by FR1–FR5 (temperature), but included in the checksum |
| Byte 10 | Checksum = `(byte0 + … + byte9) & 0xFF` |
| Type codes | `0x51` acceleration (g), `0x52` angular rate (deg/s), `0x53` attitude angle (deg). The real device **also sends `0x54`** (magnetometer), which is not part of FR1–FR5. |
| Scales | Acceleration 16.0, Gyroscope 2000.0, Angle 180.0 |
| Data rate on the real device | About 10 packets/s **per type** (about 40 packets/s in total, including `0x54`) at 9600 baud |

---

## 4. Behaviour of each member

### FR1 — `PacketValidator.IsValidChecksum(byte[] packet)`
- `packet` is an 11-byte array. Return `((packet[0] + … + packet[9]) & 0xFF) == packet[10]`.
- **Only the checksum is checked.** The header byte (`0x55`) and the type byte are **not** validated. For example, eleven `0x00` bytes is a valid packet; eleven `0xFF` bytes is not.
- Never throws for an 11-byte array. Behaviour for `null` or any other length is unspecified and not graded.

### FR2 — `PacketClassifier.Classify(byte typeCode)`
- `0x51` → `Acceleration`, `0x52` → `Gyroscope`, `0x53` → `Angle`.
- **Every other value** (including `0x54` magnetometer, `0x50`, `0x55`, `0x00` and `0xFF`) → `Unknown`.
- Never throws, for all 256 byte values.

### FR3 — `SensorConverter.Convert(byte[] payload, PacketType type)`
- `payload` is the 6 data bytes of a packet (packet indices 2–7): `xL, xH, yL, yH, zL, zH`.
- `type` selects the scale `k`: `Acceleration` 16.0, `Gyroscope` 2000.0, `Angle` 180.0.
- Per axis:
  1. `raw = (H << 8) | L`, an **unsigned** value from 0 to 65535
  2. `value = raw / 32768.0 * k`
  3. `if (value >= k) value -= 2 * k`, which wraps values of 32768 and above to negative
- Edge values: raw `0x0000` → `0.0`; `0x7FFF` → `k × 32767/32768`; `0x8000` → exactly `−k`; `0xFFFF` → `−k/32768`.
- Returns `new Vector3D(x, y, z)`. Results are compared with the reference to 3 decimal places (an absolute difference of about `1e-3`). Implement the formula exactly as written: it is exact in `double`, so a correct implementation matches the reference exactly.
- Behaviour for `PacketType.Unknown` is unspecified and not graded.

### FR4 — `PacketAssembler`
- `Feed(byte[] data)` may be called any number of times, with chunks of any length, **including empty arrays**. State persists between calls, so a packet may be split across any number of `Feed` calls at any byte position.
- **Idle:** discard bytes until a `0x55` arrives. That byte starts a candidate packet.
- **Collecting:** the next 10 bytes are taken **unconditionally**, even if one of them is `0x55`. There is no resynchronisation inside a candidate. A `0x55` inside a payload is normal: it occurs in about 1.7% of the packets in the recorded sensor data.
- **Complete:** after 11 bytes:
  - If the candidate passes FR1, raise `PacketReceived` **exactly once** with a **new** 11-byte array containing the packet. Each event gets its own array, never a buffer that is later overwritten.
  - If it fails FR1, discard it silently, without rescanning its bytes for another header.
  - Either way, return to Idle.
- **The assembler does not classify packets.** A checksum-valid packet with an unknown type code (e.g. `0x54`) raises `PacketReceived` like any other.
- Events are raised synchronously, inside `Feed`, in stream order. `Feed` never throws for any input (NFR3).
- `PacketReceived` is an ordinary C# event. Handlers may be attached (`+=`) and detached (`-=`) between `Feed` calls; only handlers attached at the time a packet completes receive it. Feeding with no handler attached is allowed: packets are still assembled, and the state still advances.

### FR5 — `StationaryDetector`
- `windowSize` (≥ 1) is the number of most recent samples considered. The window slides: when a new sample arrives and the window is full, the oldest sample drops out. FR5 suggests 0.5 s; at the real device's ~10 samples/s that is `windowSize = 5`. The caller always passes `windowSize` explicitly.
- `AddSample(accel, gyro)`: `accel` is in g and `gyro` in deg/s, exactly as FR3 produces them. Never throws.
- `IsStationary` is `false` until `windowSize` samples have been added (AC5-4).
- Once the window is full, `IsStationary` is `true` if and only if **every** sample in the window satisfies both:
  - **Condition A (rotation):** `Math.Abs(gyro.X)`, `Math.Abs(gyro.Y)` and `Math.Abs(gyro.Z)` are all **strictly less than** `gyroThreshold`.
  - **Condition B (gravity):** `Math.Abs(Math.Sqrt(ax² + ay² + az²) − gravityReference)` is **less than or equal to** `accelTolerance`.
- Condition B uses the **magnitude** of the acceleration vector, not just `Z`, so a sensor at rest in any orientation (tilted or upside down) counts as stationary.
- `IsStationary` is a property and may be read at any time, any number of times. Reading it has no side effects.

---

## 5. Out of scope for this library

FR6–FR10 are provided by a **shared scaffold**: the same code in both branches, not generated and not graded. They are listed here only so you do not implement them in `Imu.Core`.
- FR6 serial-port auto-detection (no hard-coded COM port)
- FR7 reconnection
- FR8 connection-status warning
- FR9 3D visualisation
- FR10 CSV logging

