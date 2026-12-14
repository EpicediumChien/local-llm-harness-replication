using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Interface for a serial port connection. Implementations are expected to
/// read the bytes that have become available since the previous call.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Bytes received since the previous call (empty array if none).
    /// Throws System.IO.IOException if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provider of serial ports. Must return the list of available port names
/// and be able to try to open a port at 9600 baud.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    /// <summary>
    /// Opens the port at 9600 baud; returns null if it cannot be opened
    /// (e.g. busy).
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the connection manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Configuration options for the connection manager.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Main connection manager implementation.
/// </summary>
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
        _backoff = _options.InitialBackoff;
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

    #region Detection Logic

    private void StartDetection(TimeSpan now)
    {
        // Reset state for a new detection round
        _state = ConnectionState.Detecting;
        _portList = _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToList();
        _portIndex = 0;
        _connection = null;
        _connectedPort = null;
        _detectStart = now;
        _packetQueue.Clear();

        // Do not reset backoff here; it was already initialized or doubled earlier.
        DetectingTick(now);
    }

    private void DetectingTick(TimeSpan now)
    {
        // If no packet received yet, keep trying ports in the same tick
        while (true)
        {
            // Ensure a port is opened
            if (_connection == null)
            {
                bool opened = false;
                while (_portIndex < _portList.Count)
                {
                    var portName = _portList[_portIndex++];
                    var conn = _provider.TryOpen(portName);
                    if (conn == null) continue; // try next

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
                    // All ports failed in this detection round
                    TransitionToWaiting(now);
                    return;
                }
            }

            // Read data from the open port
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

            // Process any packets that arrived
            while (_packetQueue.Count > 0)
            {
                var pkt = _packetQueue.Dequeue();
                _lastPacketTime = now;
                if (_state == ConnectionState.Detecting)
                {
                    // First valid packet -> transition to Connected
                    _state = ConnectionState.Connected;
                    _backoff = _options.InitialBackoff; // reset backoff on success
                    PacketReceived?.Invoke(pkt);
                    return;
                }
                // In Connected state (not expected here but safe)
                PacketReceived?.Invoke(pkt);
            }

            // If detection window elapsed without a packet, move to next port
            if (now - _detectStart > _options.DetectWindow)
            {
                CloseConnection();
                continue; // attempt next port immediately
            }

            // No packet yet, exit loop to await next Tick
            break;
        }
    }

    #endregion

    #region Connected Logic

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

        while (_packetQueue.Count > 0)
        {
            var pkt = _packetQueue.Dequeue();
            _lastPacketTime = now;
            PacketReceived?.Invoke(pkt);
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            CloseConnection();
            TransitionToWaiting(now);
        }
    }

    #endregion

    #region Waiting Logic

    private void WaitingTick(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            // Double backoff for the next failed attempt, capped at MaxBackoff
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            StartDetection(now);
        }
    }

    #endregion

    #region Helpers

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

    #endregion
}
