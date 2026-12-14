using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection state machine for IMU serial data.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes currently available on the serial port.
    /// </summary>
    /// <returns>Byte array; empty if nothing is available.</returns>
    /// <exception cref="IOException">Thrown when the device has been removed.</exception>
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    /// <summary>
    /// Gets the names of all serial ports currently enumerated by the OS.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a port at 9600 baud.  If the port cannot be opened
    /// (busy, removed, etc.) this returns <c>null</c>.
    /// </summary>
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

/// <summary>
/// Manages detection and reconnection of an IMU device on a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private readonly PacketAssembler _assembler = new();

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private List<string> _scanPorts = new();
    private int _scanIndex;
    private TimeSpan? _detectStart;
    private TimeSpan _nextAttempt;
    private TimeSpan _currentBackoff;
    private TimeSpan _lastPacketTime;
    private bool _disposed;

    // Flags for packet reception during different states
    private bool _packetDetectedInDetecting;
    private bool _packetReceivedFlag;
    private byte[]? _pendingPacket;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
        _assembler.PacketReceived += OnAssemblerPacketReceived;
    }

    /// <summary>
    /// Current state of the connection manager.
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// The port name that is currently connected.  Null unless <see cref="State"/> is <c>Connected</c>.
    /// </summary>
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    /// <summary>
    /// Indicates whether the UI should show a warning that data is not live.
    /// </summary>
    public bool IsWarningVisible { get; private set; } = true;

    /// <summary>
    /// Raised each time a valid 11‑byte packet is received while connected.
    /// </summary>
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the state machine.  The <paramref name="now"/> parameter must be a
    /// monotonic, non‑decreasing timestamp.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

        bool stateChanged;
        do
        {
            stateChanged = false;
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    stateChanged = true;
                    break;
                case ConnectionState.Detecting:
                    if (ProcessDetecting(now)) stateChanged = true;
                    break;
                case ConnectionState.Connected:
                    if (ProcessConnected(now)) stateChanged = true;
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now >= _nextAttempt)
                    {
                        StartDetection(now);
                        stateChanged = true;
                    }
                    break;
            }
        } while (stateChanged);

        // Update warning flag
        if (_state != ConnectionState.Connected)
        {
            IsWarningVisible = true;
        }
        else
        {
            IsWarningVisible = now - _lastPacketTime > _options.SilenceTimeout;
        }
    }

    /// <summary>
    /// Releases any open resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _currentConnection?.Dispose();
        _currentConnection = null;
    }

    #region Internal logic

    private void StartDetection(TimeSpan now)
    {
        _scanPorts = _provider.GetPortNames()
                              .OrderBy(p => p, StringComparer.Ordinal)
                              .ToList();
        _scanIndex = 0;
        AttemptOpenNextPort(now);
    }

    private bool ProcessDetecting(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen, but attempt to open next port
            AttemptOpenNextPort(now);
            return _state != ConnectionState.Detecting;
        }

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Read error during detection: immediately try next port
            CloseCurrent();
            AttemptOpenNextPort(now);
            return true;
        }

        if (data.Length > 0)
            _assembler.Feed(data);

        if (_packetDetectedInDetecting)
        {
            // Successful detection
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            // Raise event for the detected packet
            if (_pendingPacket != null)
                PacketReceived?.Invoke(_pendingPacket);
            _packetDetectedInDetecting = false;
            _pendingPacket = null;
            return true;
        }

        if (_detectStart.HasValue && now - _detectStart.Value > _options.DetectWindow)
        {
            // Detection window expired without a packet
            CloseCurrent();
            AttemptOpenNextPort(now);
            return true;
        }

        return false;
    }

    private bool ProcessConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen; reset
            _state = ConnectionState.NotStarted;
            return true;
        }

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Device removed while connected: immediately try next port
            CloseCurrent();
            AttemptOpenNextPort(now);
            return true;
        }

        if (data.Length > 0)
            _assembler.Feed(data);

        if (_packetReceivedFlag)
        {
            _lastPacketTime = now;
            if (_pendingPacket != null)
                PacketReceived?.Invoke(_pendingPacket);
            _packetReceivedFlag = false;
            _pendingPacket = null;
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            // Lost data flow: treat as lost connection
            LoseConnection(now, immediate: false);
            return true;
        }

        return false;
    }

    private void AttemptOpenNextPort(TimeSpan now)
    {
        while (_scanIndex < _scanPorts.Count)
        {
            string port = _scanPorts[_scanIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
            {
                // Could not open; try next immediately
                continue;
            }

            // Successful open
            _currentConnection = conn;
            _detectStart = now;
            _connectedPort = port;
            _state = ConnectionState.Detecting;
            return;
        }

        // No ports available: schedule backoff
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _nextAttempt = now + _currentBackoff;
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
    }

    private void CloseCurrent()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _detectStart = null;
        _packetDetectedInDetecting = false;
        _packetReceivedFlag = false;
        _pendingPacket = null;
    }

    private void LoseConnection(TimeSpan now, bool immediate)
    {
        CloseCurrent();
        _currentBackoff = _options.InitialBackoff;
        _nextAttempt = now + _currentBackoff;
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            _packetDetectedInDetecting = true;
            _pendingPacket = packet;
        }
        else if (_state == ConnectionState.Connected)
        {
            _packetReceivedFlag = true;
            _pendingPacket = packet;
        }
        // Ignore packets in other states
    }

    #endregion
}
