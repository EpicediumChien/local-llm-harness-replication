using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection state enumeration.
/// </summary>
public enum ConnectionState
{
    NotStarted,
    Detecting,
    Connected,
    WaitingToRetry
}

/// <summary>
/// Options for configuring the connection manager.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Represents a serial connection. Implemented by the provider.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns bytes available since the last call. Throws IOException if the device was removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides serial port names and attempts to open a connection.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Manages the IMU serial connection, detection, reconnection, and warning state.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler; // active assembler when connected

    // Detection state
    private IReadOnlyList<string>? _detectPorts;
    private int _detectIndex;
    private string? _detectingPort;
    private ISerialConnection? _detectingConnection;
    private PacketAssembler? _detectAssembler;
    private byte[]? _detectedPacket;
    private bool _detectPacketFound;
    private TimeSpan _detectStart;

    // Backoff / retry state
    private TimeSpan _waitUntil;
    private TimeSpan _currentBackoff;

    // Silence timeout tracking
    private TimeSpan _lastPacketTime;

    /// <summary>
    /// Raised when a valid 11‑byte packet is received while connected.
    /// </summary>
    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    /// <summary>
    /// Advances the internal state machine. <paramref name="now"/> is a monotonic time value.
    /// </summary>
    public void Tick(TimeSpan now)
    {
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

    #region State machine helpers

    private void StartDetection(TimeSpan now)
    {
        _detectPorts = _provider.GetPortNames()
                                 .OrderBy(p => p, StringComparer.Ordinal)
                                 .ToList();
        _detectIndex = 0;
        _detectStart = now;

        // Try first port
        TryNextPort(now);

        if (_detectingConnection == null)
        {
            // No port opened – start backoff immediately
            HandleDetectionFailed(now);
        }
        else
        {
            _state = ConnectionState.Detecting;
        }
    }

    private void TryNextPort(TimeSpan now)
    {
        // Dispose any previous attempt
        DisposeDetectionConnection();

        while (_detectIndex < _detectPorts.Count)
        {
            var portName = _detectPorts[_detectIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                continue; // open failed, try next
            }

            _detectingPort = portName;
            _detectingConnection = conn;
            _detectStart = now;
            _detectAssembler = new PacketAssembler();
            _detectPacketFound = false;
            _detectedPacket = null;
            _detectAssembler.PacketReceived += OnDetectPacketReceived;
            return;
        }

        // No more ports – detection failed
        _detectingConnection = null;
        _detectingPort = null;
    }

    private void OnDetectPacketReceived(byte[] packet)
    {
        _detectPacketFound = true;
        _detectedPacket = packet;
    }

    private void DetectingTick(TimeSpan now)
    {
        if (_detectingConnection == null)
            return;

        while (true)
        {
            byte[] data;
            try
            {
                data = _detectingConnection.ReadAvailable();
            }
            catch (IOException)
            {
                // Read error – treat as failure
                DisposeDetectionConnection();
                TryNextPort(now);
                if (_detectingConnection == null)
                    return;
                continue;
            }

            if (data.Length > 0)
            {
                _detectAssembler?.Feed(data);
            }

            if (_detectPacketFound)
            {
                // Successful detection
                ConnectFromDetection(now);
                return;
            }

            if (now - _detectStart >= _options.DetectWindow)
            {
                // This port failed, try next
                DisposeDetectionConnection();
                TryNextPort(now);
                if (_detectingConnection == null)
                    return;
                continue;
            }

            // No data and within window – wait for next tick
            break;
        }
    }

    private void ConnectFromDetection(TimeSpan now)
    {
        // Preserve connection info before disposing
        string? port = _detectingPort;
        ISerialConnection? conn = _detectingConnection;
        byte[]? packet = _detectedPacket;

        DisposeDetectionConnection();

        _connectedPort = port;
        _currentConnection = conn;

        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnAssemblerPacketReceived;

        // Feed the detected packet to raise the event
        if (packet != null)
        {
            _assembler.Feed(packet);
        }

        _lastPacketTime = now;
        _currentBackoff = _options.InitialBackoff;

        _state = ConnectionState.Connected;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }

    private void ConnectedTick(TimeSpan now)
    {
        if (_currentConnection == null)
            return; // should not happen

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            HandleConnectionLost(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
            _lastPacketTime = now;
        }
        else if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            HandleConnectionLost(now);
        }
    }

    private void HandleConnectionLost(TimeSpan now)
    {
        DisposeCurrentConnection();
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
    }

    private void WaitingTick(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            StartDetection(now);
        }
    }

    private void HandleDetectionFailed(TimeSpan now)
    {
        DisposeDetectionConnection();
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
    }

    #endregion

    #region Resource cleanup

    private void DisposeDetectionConnection()
    {
        if (_detectAssembler != null)
        {
            _detectAssembler.PacketReceived -= OnDetectPacketReceived;
            _detectAssembler = null;
        }
        _detectingConnection?.Dispose();
        _detectingConnection = null;
        _detectingPort = null;
    }

    private void DisposeCurrentConnection()
    {
        _assembler = null;
        _currentConnection?.Dispose();
        _currentConnection = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        DisposeDetectionConnection();
        DisposeCurrentConnection();
    }

    #endregion
}
