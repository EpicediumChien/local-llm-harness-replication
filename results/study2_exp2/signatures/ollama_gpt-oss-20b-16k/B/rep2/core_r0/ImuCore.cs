using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private readonly Queue<byte[]> _packetQueue = new();
    private IReadOnlyList<string> _portList = Array.Empty<string>();
    private int _portIndex;
    private TimeSpan _detectStart;
    private TimeSpan _waitUntil;
    private TimeSpan _backoff;
    private TimeSpan _lastPacketTime;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (_disposed) return;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectingTick(now);
                break;
            case ConnectionState.Connected:
                ConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitingTick(now);
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseConnection();
        PacketReceived = null;
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _portList = _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToList();
        _portIndex = 0;
        _connection = null;
        _connectedPort = null;
        _detectStart = now;
        _backoff = _options.InitialBackoff;
        _packetQueue.Clear();
    }

    private void DetectingTick(TimeSpan now)
    {
        while (true)
        {
            // Try to open next port if none open
            if (_connection == null)
            {
                bool opened = false;
                while (_portIndex < _portList.Count)
                {
                    var portName = _portList[_portIndex++];
                    var conn = _provider.TryOpen(portName);
                    if (conn == null) continue;
                    _connection = conn;
                    _connectedPort = portName;
                    _assembler = new PacketAssembler();
                    _assembler.PacketReceived += OnAssemblerPacket;
                    _detectStart = now;
                    opened = true;
                    break;
                }
                if (!opened)
                {
                    TransitionToWaiting(now);
                    return;
                }
            }

            // Read data
            try
            {
                var data = _connection!.ReadAvailable();
                if (data.Length > 0)
                    _assembler?.Feed(data);
            }
            catch (IOException)
            {
                CloseConnection();
                continue; // try next port immediately
            }

            // Process packets
            while (_packetQueue.Count > 0)
            {
                var pkt = _packetQueue.Dequeue();
                _lastPacketTime = now;
                if (_state == ConnectionState.Detecting)
                {
                    // First packet detected -> connect
                    _state = ConnectionState.Connected;
                    _backoff = _options.InitialBackoff;
                    PacketReceived?.Invoke(pkt);
                    return;
                }
                // In Connected state
                PacketReceived?.Invoke(pkt);
            }

            // If detection window elapsed without packet, try next port
            if (now - _detectStart > _options.DetectWindow)
            {
                CloseConnection();
                continue; // loop to next port
            }

            // No packet yet, exit to wait for next Tick
            break;
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        try
        {
            var data = _connection?.ReadAvailable();
            if (data != null && data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            CloseConnection();
            TransitionToWaiting(now);
            return;
        }

        // Process packets
        while (_packetQueue.Count > 0)
        {
            var pkt = _packetQueue.Dequeue();
            _lastPacketTime = now;
            PacketReceived?.Invoke(pkt);
        }

        // Silence timeout
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            CloseConnection();
            TransitionToWaiting(now);
        }
    }

    private void WaitingTick(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            // Double backoff for next failure
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            StartDetection(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _waitUntil = now + _backoff;
        CloseConnection();
    }

    private void CloseConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnAssemblerPacket;
            _assembler = null;
        }
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
        _connectedPort = null;
    }

    private void OnAssemblerPacket(byte[] packet)
    {
        _packetQueue.Enqueue(packet);
    }
}
