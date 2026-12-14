using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can read bytes.  
/// The host must call <see cref="ReadAvailable"/> periodically.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes currently available from the device.
    /// </summary>
    /// <returns>All bytes read; empty array if none.</returns>
    /// <exception cref="IOException">Thrown if the device has been removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides access to the serial port system.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all serial ports currently present.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Attempts to open a serial port at 9600 baud.
    /// </summary>
    /// <returns>A connection if successful; otherwise <c>null</c>.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Possible states of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options controlling the behaviour of the <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection, connection, reconnection and warning logic for an IMU device.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;

    private string[] _ports = Array.Empty<string>();
    private int _portIndex = 0;

    private TimeSpan _backoff;
    private TimeSpan _nextRetryTime;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _currentAssembler;

    private TimeSpan _currentTickTime;

    // Detection phase
    private bool _packetReceivedDuringDetection;
    private byte[]? _detectedPacket;

    // Handlers
    private readonly Action<byte[]> _detectHandler;
    private readonly Action<byte[]> _connectedHandler;

    /// <summary>
    /// Raised when a valid 11‑byte packet is received while connected.
    /// </summary>
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Creates a new connection manager.
    /// </summary>
    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;

        _detectHandler = packet =>
        {
            _packetReceivedDuringDetection = true;
            _detectedPacket = packet;
        };

        _connectedHandler = packet =>
        {
            _lastPacketTime = _currentTickTime;
            PacketReceived?.Invoke(packet);
        };
    }

    /// <summary>
    /// Current state of the manager.
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// Name of the port currently connected to, or <c>null</c> if not connected.
    /// </summary>
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    /// <summary>
    /// Indicates whether the UI should show a warning that data is not live.
    /// </summary>
    public bool IsWarningVisible => _isWarningVisible;

    /// <summary>
    /// Advances the manager state.
    /// </summary>
    /// <param name="now">Monotonic timestamp in ticks.</param>
    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                DetectLoop(now);
                break;
            case ConnectionState.Detecting:
                DetectLoop(now);
                break;
            case ConnectionState.Connected:
                ConnectedLoop(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                }
                break;
        }

        UpdateWarning(now);
    }

    private TimeSpan _lastPacketTime;

    private void DetectLoop(TimeSpan now)
    {
        // Load and sort port names once per detection cycle
        if (_ports.Length == 0)
        {
            _ports = _provider.GetPortNames()
                              .OrderBy(p => p, StringComparer.Ordinal)
                              .ToArray();
            _portIndex = 0;
        }

        while (true)
        {
            if (_portIndex >= _ports.Length)
            {
                // All ports tried – schedule retry
                SetWaiting(now);
                return;
            }

            var port = _ports[_portIndex];

            if (_currentConnection == null)
            {
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    _portIndex++;
                    continue;
                }

                _currentConnection = conn;
                _currentAssembler = new PacketAssembler();
                _currentAssembler.PacketReceived += _detectHandler;
                _detectionStartTime = now;
            }

            try
            {
                var data = _currentConnection.ReadAvailable();
                _currentAssembler?.Feed(data);
            }
            catch (IOException)
            {
                DisposeConnection();
                _portIndex++;
                continue;
            }

            if (_packetReceivedDuringDetection)
            {
                // IMU found
                _connectedPort = port;
                _state = ConnectionState.Connected;
                _lastPacketTime = now;

                // Switch handler for subsequent packets
                _currentAssembler!.PacketReceived -= _detectHandler;
                _currentAssembler.PacketReceived += _connectedHandler;

                // Emit the packet
                PacketReceived?.Invoke(_detectedPacket!);

                // Reset flags
                _packetReceivedDuringDetection = false;
                _detectedPacket = null;

                // Reset backoff
                _backoff = _options.InitialBackoff;
                _portIndex = 0;

                return;
            }

            if (now - _detectionStartTime >= _options.DetectWindow)
            {
                // Detection window expired – try next port
                DisposeConnection();
                _portIndex++;
                continue;
            }

            // Still waiting for a packet
            break;
        }
    }

    private TimeSpan _detectionStartTime;

    private void ConnectedLoop(TimeSpan now)
    {
        try
        {
            var data = _currentConnection!.ReadAvailable();
            _currentAssembler!.Feed(data);
        }
        catch (IOException)
        {
            // Lost connection – schedule retry
            DisposeConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _portIndex = 0;
            _connectedPort = null;
        }
    }

    private void SetWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        DisposeConnection();
        _portIndex = 0;
    }

    private void UpdateWarning(TimeSpan now)
    {
        if (_state == ConnectionState.Connected)
        {
            _isWarningVisible = now - _lastPacketTime >= _options.SilenceTimeout;
        }
        else
        {
            _isWarningVisible = true;
        }
    }

    private void DisposeConnection()
    {
        if (_currentConnection != null)
        {
            _currentAssembler?.PacketReceived -= _detectHandler;
            _currentAssembler?.PacketReceived -= _connectedHandler;
            _currentConnection.Dispose();
            _currentConnection = null;
            _currentAssembler = null;
        }
        _connectedPort = null;
    }

    /// <summary>
    /// Disposes the manager and any open connection.
    /// </summary>
    public void Dispose()
    {
        DisposeConnection();
        _state = ConnectionState.NotStarted;
    }
}
