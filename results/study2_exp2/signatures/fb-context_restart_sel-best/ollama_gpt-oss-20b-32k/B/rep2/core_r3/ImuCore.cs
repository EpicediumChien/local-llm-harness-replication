using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Manages connection to an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;

    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection state
    private List<string> _sortedPorts = new();
    private int _detectionPortIndex;
    private TimeSpan _currentPortOpenTime;

    // Timing
    private TimeSpan _nextAttemptTime;
    private TimeSpan _currentBackoff;

    // Last packet timing
    private TimeSpan _lastPacketTime;
    private TimeSpan _lastEventTimestamp;

    private readonly Action<byte[]> _packetHandler;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
        _packetHandler = PacketAssemblerHandler;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the state machine. <paramref name="now"/> must be a monotonic time value.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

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
                if (now >= _nextAttemptTime)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectionPortIndex = 0;
        _sortedPorts = _provider.GetPortNames().OrderBy(s => s, StringComparer.Ordinal).ToList();

        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;

        _assembler = new PacketAssembler();
        _assembler.PacketReceived += _packetHandler;
    }

    private void DetectingTick(TimeSpan now)
    {
        while (true)
        {
            // Open next port if needed
            if (_connection == null)
            {
                if (_detectionPortIndex >= _sortedPorts.Count)
                {
                    // No more ports to try
                    DetectionFailed(now);
                    return;
                }

                string port = _sortedPorts[_detectionPortIndex++];
                ISerialConnection? conn = _provider.TryOpen(port);
                if (conn == null) continue; // try next port

                _connection = conn;
                _connectedPort = port;
                _currentPortOpenTime = now;
            }

            // Read data from the current port
            ReadFromConnection(now);

            // If we are already connected (packet received), stop detection
            if (_state == ConnectionState.Connected)
                return;

            // Check if the current port has timed out
            if (now - _currentPortOpenTime >= _options.DetectWindow)
            {
                // Close and try next port
                _connection.Dispose();
                _connection = null;
                _connectedPort = null;
                continue;
            }

            // No packet yet and still within window; wait for next Tick
            break;
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        ReadFromConnection(now);

        // Check silence timeout
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            ConnectionLost(now);
        }
    }

    private void ReadFromConnection(TimeSpan now)
    {
        if (_connection == null) return;

        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _lastEventTimestamp = now;
                _assembler?.Feed(data);
            }
        }
        catch (IOException)
        {
            // In detecting state treat as port failure; in connected state treat as lost connection
            if (_state == ConnectionState.Detecting)
            {
                _connection.Dispose();
                _connection = null;
                _connectedPort = null;
            }
            else // Connected
            {
                ConnectionLost(now);
            }
        }
    }

    private void DetectionFailed(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
        _state = ConnectionState.WaitingToRetry;
        _nextAttemptTime = now + _currentBackoff;
        // Double backoff
        long newTicks = _currentBackoff.Ticks * 2;
        if (newTicks > _options.MaxBackoff.Ticks) newTicks = _options.MaxBackoff.Ticks;
        _currentBackoff = TimeSpan.FromTicks(newTicks);
    }

    private void ConnectionLost(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
        _state = ConnectionState.WaitingToRetry;
        _nextAttemptTime = now + _currentBackoff;
        // Double backoff
        long newTicks = _currentBackoff.Ticks * 2;
        if (newTicks > _options.MaxBackoff.Ticks) newTicks = _options.MaxBackoff.Ticks;
        _currentBackoff = TimeSpan.FromTicks(newTicks);
    }

    private void PacketAssemblerHandler(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            // Successful detection
            _state = ConnectionState.Connected;
            _lastPacketTime = _lastEventTimestamp;
            _currentBackoff = _options.InitialBackoff; // reset backoff on success
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _lastEventTimestamp;
            PacketReceived?.Invoke(packet);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _connection?.Dispose();
        _assembler?.PacketReceived -= _packetHandler;
    }
}
