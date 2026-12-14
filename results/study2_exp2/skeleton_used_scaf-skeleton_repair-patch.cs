using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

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
    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null) { }
    public ConnectionState State { get; }       // NotStarted until the first Tick
    public string? ConnectedPort { get; }       // null unless State is Connected
    public bool IsWarningVisible { get; }       // FR8
    public event Action<byte[]>? PacketReceived; // each valid 11-byte packet, once Connected
    public void Tick(TimeSpan now) => throw new NotImplementedException(); // now: monotonic, non-decreasing
    public void Dispose() { }
}
