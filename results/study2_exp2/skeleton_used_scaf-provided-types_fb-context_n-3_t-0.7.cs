using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
namespace Imu.Core;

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
