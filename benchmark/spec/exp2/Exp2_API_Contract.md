# Connection Manager: Public API Contract (FR6-FR8)

## Rules

- All types live in namespace `Imu.Core`, in the same class library as `PacketValidator` and `PacketAssembler`, targeting .NET 10.
- Public members must match the signatures below exactly. Additional private/internal members are allowed.

```csharp
namespace Imu.Core;

public interface ISerialConnection : IDisposable
{
    // Bytes received since the previous call (empty array if none).
    // Throws System.IO.IOException if the device has been removed.
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    // Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
    ISerialConnection? TryOpen(string portName);
}

public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

public sealed class ConnectionManager : IDisposable
{
    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null);
    public ConnectionState State { get; }       // NotStarted until the first Tick
    public string? ConnectedPort { get; }       // null unless State is Connected
    public bool IsWarningVisible { get; }       // FR8
    public event Action<byte[]>? PacketReceived; // each valid 11-byte packet, once Connected
    public void Tick(TimeSpan now);              // now: monotonic, non-decreasing
    public void Dispose();
}
```

---

## Clarifications

### Scanning (FR6)
- The first `Tick` moves `State` from `NotStarted` to `Detecting` and starts a scan.
- A scan enumerates the port names once, when it begins, and tries them in ascending ordinal (`StringComparer.Ordinal`) order, one at a time.
- A port is "opened" at the `now` of the `Tick` in which `TryOpen` was called. Its detection window expires when `now - openedAt >= DetectWindow` (the boundary instant counts as expired).
- If `TryOpen` returns null, or `ReadAvailable` throws `IOException` during detection, that port is abandoned immediately and the next port is tried within the same `Tick`.
- On each `Tick`, the port under test is read once with `ReadAvailable` and the bytes are fed to a `PacketAssembler` created for that port (no leftover bytes between ports or connections).
- The first valid packet makes that port the connected port: `State = Connected`, `ConnectedPort` is set, and `PacketReceived` is raised for that packet. Any packets completed by the same read are also raised, in order.
- An expired window abandons the port (connection disposed) and the next port is tried within the same `Tick`.
- If the port list is empty, or every port was abandoned, the scan has failed.

### Failed scans, loss and backoff (FR7)
- A failed scan, or a lost connection, sets `State = WaitingToRetry` and records the failure time `t`. The connection (if any) is disposed.
- The k-th consecutive failure (k = 1, 2, ...) waits `min(InitialBackoff * 2^(k-1), MaxBackoff)`.
- The wait ends when `now - t >= wait`; the same `Tick` then starts a new scan (`State = Detecting`). Ports are not enumerated during the wait.
- Becoming `Connected` resets the consecutive-failure count to 0, so the first wait after a later loss is `InitialBackoff` again.
- Loss: `ReadAvailable` throws `IOException`, or `now - lastValidPacketTime >= SilenceTimeout`, where `lastValidPacketTime` is the time of the most recent valid packet, or the connection time if none has arrived since connecting.

### Warning and lifecycle (FR8)
- `IsWarningVisible` is `true` in every state except `Connected`, including `NotStarted`.
- Every connection that is opened is disposed exactly once, when it is abandoned, lost, or when the manager is disposed.
- `PacketReceived` is raised synchronously inside `Tick`, in stream order.
- After `Dispose`, `Tick` does nothing.
