using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents an open serial connection.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all available bytes from the port.
    /// </summary>
    /// <returns>Byte array of data read. Empty if no data.</returns>
    /// <exception cref="IOException">Thrown when the device has been removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides the names of available serial ports and can open a port.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all available serial ports.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Attempts to open the specified port at 9600 baud.
    /// </summary>
    /// <param name="portName">Port name.</param>
    /// <returns>ISerialConnection if successful; otherwise null.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the connection manager.
/// </summary>
public enum ConnectionState
{
    NotStarted,
    Detecting,
    Connected,
    WaitingToRetry
}

/// <summary>
/// Options controlling detection and reconnection timing.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection, connection, reconnection and warning state for an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _currentPortName;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private TimeSpan _detectionStart;
    private string[] _ports = Array.Empty<string>();
    private int _detectionPortIndex;
    private TimeSpan _nextBackoff;
    private TimeSpan? _nextRetryTime;
    private TimeSpan _now;
    private TimeSpan _lastPacketTime;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _nextBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _currentPortName : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public void Tick(TimeSpan now)
    {
        _now = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectTick(now);
                break;
            case ConnectionState.Connected:
                ConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitTick(now);
                break;
        }
    }

    public void Dispose()
    {
        CloseCurrentConnection();
        _state = ConnectionState.NotStarted;
    }

    #region Detection and Connection Logic

    private void StartDetection(TimeSpan now)
    {
        _ports = _provider.GetPortNames()
                          .OrderBy(s => s, StringComparer.Ordinal)
                          .ToArray();
        _detectionPortIndex = 0;
        _state = ConnectionState.Detecting;
        DetectTick(now);
    }

    private void DetectTick(TimeSpan now)
    {
        while (true)
        {
            if (_state != ConnectionState.Detecting) return;

            if (_currentConnection == null)
            {
                OpenNextPort(now);
                if (_currentConnection == null) return; // All ports tried, failure handled
            }

            try
            {
                var data = _currentConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler?.Feed(data);
                    if (_state != ConnectionState.Detecting) return;
                }
            }
            catch (IOException)
            {
                CloseCurrentConnection();
                continue; // try next port
            }

            if (now - _detectionStart >= _options.DetectWindow)
            {
                CloseCurrentConnection();
                continue; // try next port
            }

            break; // no packet yet, still within window
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler?.Feed(data);
                // last packet time will be updated in packet handler
            }
        }
        catch (IOException)
        {
            FailConnection(now);
            return;
        }

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            FailConnection(now);
            return;
        }
    }

    private void WaitTick(TimeSpan now)
    {
        if (_nextRetryTime.HasValue && now >= _nextRetryTime.Value)
        {
            StartDetection(now);
        }
    }

    #endregion

    #region Port Management

    private void OpenNextPort(TimeSpan now)
    {
        while (_detectionPortIndex < _ports.Length)
        {
            string port = _ports[_detectionPortIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null) continue; // open failed, try next

            _currentConnection = conn;
            _currentPortName = port;
            _detectionStart = now;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnPacketReceived;
            return;
        }

        FailDetection(now);
    }

    private void CloseCurrentConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnPacketReceived;
            _assembler = null;
        }
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentPortName = null;
    }

    private void FailDetection(TimeSpan now)
    {
        _nextRetryTime = now + _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    private void FailConnection(TimeSpan now)
    {
        _nextRetryTime = now + _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    #endregion

    #region Packet Handling

    private void OnPacketReceived(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            _state = ConnectionState.Connected;
            _nextBackoff = _options.InitialBackoff;
            _lastPacketTime = _now;
            PacketReceived?.Invoke(packet);
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _now;
            PacketReceived?.Invoke(packet);
        }
    }

    #endregion
}
