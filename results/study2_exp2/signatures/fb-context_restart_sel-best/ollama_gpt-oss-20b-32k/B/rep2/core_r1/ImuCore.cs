using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

/// <summary>
/// Represents an open serial connection that can read available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns the bytes received since the previous call.
    /// Throws System.IO.IOException if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides available serial port names and attempts to open a port at 9600 baud.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all available serial ports.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the specified port at 9600 baud.
    /// Returns null if it cannot be opened (e.g. busy).
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Represents the state of the connection manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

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
/// Manages detection, connection, reconnection, and warning state for an IMU device.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private List<string> _sortedPorts = new();
    private int _currentPortIndex;
    private TimeSpan _detectStart;
    private string? _currentPortName;
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _currentBackoff;
    private bool _packetReceivedThisTick;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                HandleDetection(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    // Reset backoff for a fresh detection attempt
                    StartDetection(now);
                }
                break;
        }
    }

    #region Private Helpers

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectStart = now;
        _currentPortIndex = 0;
        CloseConnection();

        // Sort ports once per detection attempt
        _sortedPorts = new List<string>(_provider.GetPortNames());
        _sortedPorts.Sort(StringComparer.Ordinal);

        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnDetectionPacketReceived;
    }

    private void HandleDetection(TimeSpan now)
    {
        _packetReceivedThisTick = false;

        while (true)
        {
            // Open next port if needed
            if (_currentConnection == null)
            {
                if (_currentPortIndex >= _sortedPorts.Count)
                {
                    // All ports exhausted without success
                    TransitionToWaiting(now);
                    return;
                }

                string port = _sortedPorts[_currentPortIndex++];
                ISerialConnection? conn = _provider.TryOpen(port);

                if (conn == null)
                {
                    // Failed to open, try next port immediately
                    continue;
                }

                _currentConnection = conn;
                _currentPortName = port;
                _detectStart = now;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnDetectionPacketReceived;
            }

            // Read and feed
            byte[] buffer;
            try
            {
                buffer = _currentConnection.ReadAvailable();
            }
            catch (IOException)
            {
                // Connection lost while detecting
                CloseConnection();
                // Try next port immediately
                continue;
            }

            _assembler.Feed(buffer);

            if (_packetReceivedThisTick)
            {
                // Detected packet; connect
                ConnectFromDetection(now);
                return;
            }

            // Check detection window for current port
            if (now - _detectStart >= _options.DetectWindow)
            {
                // Timeout for this port; move to next port
                CloseConnection();
                // Continue loop to open next port
                continue;
            }

            // No packet and still within window – nothing more to do this tick
            return;
        }
    }

    private void ConnectFromDetection(TimeSpan now)
    {
        // Detected packet; transition to Connected state
        _assembler.PacketReceived -= OnDetectionPacketReceived;
        _assembler.PacketReceived += OnConnectedPacketReceived;

        _connectedPort = _currentPortName;
        _lastPacketTime = now;
        _state = ConnectionState.Connected;

        // Reset backoff after a successful connection
        _currentBackoff = _options.InitialBackoff;
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        _packetReceivedThisTick = false;

        byte[] buffer;
        try
        {
            buffer = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            CloseConnection();
            TransitionToWaiting(now);
            return;
        }

        _assembler?.Feed(buffer);

        if (_packetReceivedThisTick)
        {
            _lastPacketTime = now;
        }

        // Silence timeout check
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            CloseConnection();
            TransitionToWaiting(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
        _lastPacketTime = TimeSpan.Zero;
        _nextRetryTime = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        CloseConnection();
    }

    private void CloseConnection()
    {
        if (_currentConnection != null)
        {
            _currentConnection.Dispose();
            _currentConnection = null;
        }

        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnDetectionPacketReceived;
            _assembler.PacketReceived -= OnConnectedPacketReceived;
            _assembler = null;
        }

        _currentPortName = null;
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        _packetReceivedThisTick = true;
    }

    private void OnConnectedPacketReceived(byte[] packet)
    {
        _packetReceivedThisTick = true;
        PacketReceived?.Invoke(packet);
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseConnection();
        PacketReceived = null;
    }
}
