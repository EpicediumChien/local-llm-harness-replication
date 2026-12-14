using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imu.Core;

namespace Imu.Tests.Exp2;

public static class Bytes
{
    public static byte[] FromHex(string hex) =>
        hex.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => Convert.ToByte(h, 16)).ToArray();
}

// Each ReadAvailable consumes one script entry: hex bytes ("" = nothing received),
// or "IOException". Once the script is exhausted it returns no bytes.
public sealed class FakeConnection : ISerialConnection
{
    public const string IOError = "IOException";
    private readonly Queue<string> _reads;

    public FakeConnection(params string[] reads) => _reads = new Queue<string>(reads);

    public byte[] ReadAvailable()
    {
        if (_reads.Count == 0) return Array.Empty<byte>();
        string read = _reads.Dequeue();
        if (read == IOError) throw new IOException("device removed");
        return Bytes.FromHex(read);
    }

    public void Dispose() { }
}

// TryOpen returns the next result queued for that port, or null when none is queued.
public sealed class FakePortProvider : ISerialPortProvider
{
    private readonly Dictionary<string, Queue<ISerialConnection?>> _opens = new(StringComparer.Ordinal);
    private string[] _ports;

    public FakePortProvider(params string[] ports) => _ports = ports;

    public void SetPorts(params string[] ports) => _ports = ports;

    public void QueueOpen(string port, ISerialConnection? result)
    {
        if (!_opens.TryGetValue(port, out var queue)) _opens[port] = queue = new Queue<ISerialConnection?>();
        queue.Enqueue(result);
    }

    public IReadOnlyList<string> GetPortNames() => _ports.ToArray();

    public ISerialConnection? TryOpen(string portName) =>
        _opens.TryGetValue(portName, out var queue) && queue.Count > 0 ? queue.Dequeue() : null;
}
