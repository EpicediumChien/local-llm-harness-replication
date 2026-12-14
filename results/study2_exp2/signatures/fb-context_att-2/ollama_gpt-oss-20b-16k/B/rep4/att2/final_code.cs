using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Interface representing a serial connection that can be read from and disposed.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all available bytes from the connection.
    /// </summary>
    /// <returns>Array of bytes read. Empty if none.</returns>
    /// <exception cref="IOException">Thrown when the device is removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Interface for obtaining available serial port names and opening a connection.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Gets the list of available port names.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a serial port at 9600 baud.
    /// </summary>
    /// <param name="portName">The port name.</param>
    /// <returns>Opened connection or null if cannot open.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Possible states of the <see cref="ConnectionManager"/>.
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
/// Manages detection, connection, and reconnection logic for an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    /* Detection context */
    private IReadOnlyList<string>? _detectionPorts;
    private int _detectionIndex;
    private ISerialConnection? _detectionConnection;
    private PacketAssembler? _detectionAssembler;
    private TimeSpan _detectionStartTime;
    private bool _detectionPacketFound;
    private byte[]? _detectionPacket;

    /* Reconnection back‑off */
    private TimeSpan _backoff;
    private TimeSpan _nextAttemptTime;

    /* Silence detection */
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the manager state machine by the supplied monotonic time.
    /// </summary>
    /// <param name="now">Monotonic time.</param>
    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttemptTime)
                    StartDetection(now);
                break;
            case ConnectionState.Detecting:
                HandleDetection(now);
                break;
            case ConnectionState.Connected:
                HandleConnected(now);
                break;
        }
    }

    #region Detection logic

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;

        _detectionPorts = _provider.GetPortNames()
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        _detectionIndex = 0;
        _detectionConnection = null;
        _detectionAssembler = null;
        _detectionPacketFound = false;
        _detectionPacket = null;

        OpenNextDetectionPort(now);
    }

    private void OpenNextDetectionPort(TimeSpan now)
    {
        // All ports tried -> schedule retry
        if (_detectionIndex >= (_detectionPorts?.Count ?? 0))
        {
            ClearDetectionContext();
            ScheduleNextAttempt(now);
            return;
        }

        string portName = _detectionPorts![_detectionIndex++];
        ISerialConnection? conn = null;
        try
        {
            conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                // Open failed, try next port
                OpenNextDetectionPort(now);
                return;
            }

            _detectionConnection = conn;
            _detectionAssembler = new PacketAssembler();
            _detectionAssembler.PacketReceived += OnDetectionPacketReceived;
            _detectionPacketFound = false;
            _detectionPacket = null;
            _detectionStartTime = now;

            // Read initial data
            byte[] data;
            try
            {
                data = conn.ReadAvailable();
            }
            catch (IOException)
            {
                // Read error, close and try next port
                conn.Dispose();
                _detectionConnection = null;
                _detectionAssembler = null;
                OpenNextDetectionPort(now);
                return;
            }

            _detectionAssembler.Feed(data);

            if (_detectionPacketFound)
            {
                // Packet detected immediately
                TransitionToConnected(portName, _detectionPacket!, now);
                // Detection context cleared in TransitionToConnected
                return;
            }
        }
        catch
        {
            // Any exception closes the connection and tries next port
            conn?.Dispose();
            _detectionConnection = null;
            _detectionAssembler = null;
            OpenNextDetectionPort(now);
        }
    }

    private void HandleDetection(TimeSpan now)
    {
        if (_detectionConnection == null || _detectionAssembler == null)
        {
            // Unexpected state – schedule retry
            ClearDetectionContext();
            ScheduleNextAttempt(now);
            return;
        }

        // Read new data
        byte[] data;
        try
        {
            data = _detectionConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost during detection
            _detectionConnection.Dispose();
            _detectionConnection = null;
            _detectionAssembler = null;
            OpenNextDetectionPort(now);
            return;
        }

        if (data.Length > 0)
            _detectionAssembler.Feed(data);

        if (_detectionPacketFound)
        {
            string detectedPort = _detectionPorts![_detectionIndex - 1];
            TransitionToConnected(detectedPort, _detectionPacket!, now);
            // Detection context cleared in TransitionToConnected
            return;
        }

        if (now - _detectionStartTime >= _options.DetectWindow)
        {
            // Window expired, move to next port
            _detectionConnection.Dispose();
            _detectionConnection = null;
            _detectionAssembler = null;
            OpenNextDetectionPort(now);
        }
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        _detectionPacketFound = true;
        _detectionPacket = packet;
    }

    private void ClearDetectionContext()
    {
        _detectionConnection?.Dispose();
        _detectionConnection = null;
        _detectionAssembler = null;
        _detectionPorts = null;
        _detectionIndex = 0;
        _detectionPacketFound = false;
        _detectionPacket = null;
    }

    #endregion

    #region Connected logic

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
        {
            // Should not happen – treat as lost connection
            LoseConnection(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            LoseConnection(now);
            return;
        }

        if (data.Length > 0)
            _assembler.Feed(data);

        // Silence detection
        if (now - _lastPacketTime >= _options.SilenceTimeout)
            LoseConnection(now);
    }

    #endregion

    #region Transition helpers

    private void TransitionToConnected(string portName, byte[] firstPacket, TimeSpan now)
    {
        // Dispose any previous connection
        _connection?.Dispose();

        _connectedPort = portName;
        _state = ConnectionState.Connected;

        // Reset back‑off
        _backoff = TimeSpan.Zero;
        _nextAttemptTime = TimeSpan.Zero;

        // The detection connection becomes the active connection
        _connection = _detectionConnection;
        _detectionConnection = null; // ownership transferred

        // Prepare assembler
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += packet =>
        {
            // Update last packet time on every packet
            _lastPacketTime = now;
            PacketReceived?.Invoke(packet);
        };

        // Raise event for the first packet
        PacketReceived?.Invoke(firstPacket);
        _lastPacketTime = now;

        // Clear detection context
        ClearDetectionContext();
    }

    private void LoseConnection(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;

        // Back‑off logic
        if (_backoff == TimeSpan.Zero)
            _backoff = _options.InitialBackoff;
        else
            _backoff = Min(_backoff * 2, _options.MaxBackoff);

        _nextAttemptTime = now + _backoff;
        _state = ConnectionState.WaitingToRetry;
    }

    private void ScheduleNextAttempt(TimeSpan now)
    {
        // Back‑off logic same as LoseConnection
        if (_backoff == TimeSpan.Zero)
            _backoff = _options.InitialBackoff;
        else
            _backoff = Min(_backoff * 2, _options.MaxBackoff);

        _nextAttemptTime = now + _backoff;
        _state = ConnectionState.WaitingToRetry;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    #endregion

    #region IDisposable

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _detectionConnection?.Dispose();
        _detectionConnection = null;
        _detectionAssembler = null;
        _state = ConnectionState.NotStarted;
        _connectedPort = null;
    }

    #endregion
}
