using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection to a serial device that may throw <see cref="IOException"/> when the
/// device is removed or otherwise unavailable.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Bytes received since the previous call (empty array if none).
    /// </summary>
    /// <exception cref="IOException">Thrown if the device has been removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides access to the serial ports present on the system.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// The names of the ports currently present.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a port at 9600 baud.
    /// </summary>
    /// <param name="portName">The name of the port to open.</param>
    /// <returns>
    /// A connection if the port could be opened, or <c>null</c> if the port could
    /// not be opened (e.g. it is already in use).
    /// </returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState
{
    NotStarted,
    Detecting,
    Connected,
    WaitingToRetry
}

/// <summary>
/// Options controlling the connection behaviour.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages the connection to an IMU over a serial port, handling automatic port
/// detection, reconnection and warning state.  All time and I/O are injected
/// through <see cref="Tick"/>.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection helpers
    private IReadOnlyList<string> _portNames = Array.Empty<string>();
    private int _currentPortIndex;
    private ISerialConnection? _detectionConnection;
    private PacketAssembler? _detectionAssembler;
    private string? _detectionPortName;
    private TimeSpan? _detectionStart;

    // Retry/backoff helpers
    private TimeSpan _backoff;
    private TimeSpan _waitUntil;

    // Packet timing
    private TimeSpan _lastPacketTime;
    private TimeSpan _currentNow;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    /// <summary>
    /// Advances the internal state machine using the provided monotonic time stamp.
    /// </summary>
    /// <param name="now">Monotonic time stamp, non‑decreasing.</param>
    public void Tick(TimeSpan now)
    {
        _currentNow = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                HandleDetecting(now);
                break;
            case ConnectionState.Connected:
                HandleConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _waitUntil)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _detectionConnection?.Dispose();
        _connection = null;
        _detectionConnection = null;
        _assembler = null;
        _detectionAssembler = null;
    }

    #region Private helpers

    private void StartDetection(TimeSpan now)
    {
        // Reset any old detection state
        CloseDetectionConnection();
        _detectionStart = null;

        _state = ConnectionState.Detecting;
        _connectedPort = null;
        _portNames = _provider.GetPortNames().OrderBy(p => p).ToArray();
        _currentPortIndex = 0;
        OpenNextPort(now);
    }

    private void OpenNextPort(TimeSpan now)
    {
        while (_currentPortIndex < _portNames.Count)
        {
            var portName = _portNames[_currentPortIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                // Failed to open this port – try next
                continue;
            }

            // Successfully opened port – start detection window
            _detectionConnection = conn;
            _detectionPortName = portName;
            _detectionStart = now;
            _detectionAssembler = new PacketAssembler();
            _detectionAssembler.PacketReceived += OnDetectionPacket;

            try
            {
                var data = conn.ReadAvailable();
                _detectionAssembler.Feed(data);
            }
            catch (IOException)
            {
                // Opened but immediately failed – treat as failure
                CloseDetectionConnection();
                continue;
            }

            // If a packet was received during this read, OnDetectionPacket will have switched to Connected
            return;
        }

        // No ports left – schedule retry
        ScheduleRetry(now);
    }

    private void HandleDetecting(TimeSpan now)
    {
        if (_state != ConnectionState.Detecting)
        {
            // State changed to Connected during processing
            return;
        }

        if (_detectionConnection == null)
        {
            // No connection yet – try next port
            OpenNextPort(now);
            return;
        }

        try
        {
            var data = _detectionConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _detectionAssembler?.Feed(data);
            }
        }
        catch (IOException)
        {
            // Device removed while detecting
            CloseDetectionConnection();
            OpenNextPort(now);
            return;
        }

        // Check if detection window expired
        if (_detectionStart.HasValue &&
            now - _detectionStart.Value > _options.DetectWindow)
        {
            // Failed to detect a packet within the window
            CloseDetectionConnection();
            OpenNextPort(now);
            return;
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            // Should not happen – treat as lost
            ScheduleRetry(now);
            return;
        }

        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler?.Feed(data);
            }
        }
        catch (IOException)
        {
            // Connection lost
            _connection.Dispose();
            _connection = null;
            _assembler = null;
            ScheduleRetry(now);
            return;
        }

        // Check silence timeout
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _connection.Dispose();
            _connection = null;
            _assembler = null;
            ScheduleRetry(now);
        }
    }

    private void OnDetectionPacket(byte[] packet)
    {
        // Transition to connected state
        _state = ConnectionState.Connected;
        _connectedPort = _detectionPortName;
        _lastPacketTime = _currentNow;

        // Keep the connection for normal operation
        _connection = _detectionConnection;
        _detectionConnection = null;

        // Prepare assembler for normal operation
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnNormalPacket;

        // Emit the packet that triggered connection
        PacketReceived?.Invoke(packet);

        // Clean up detection artifacts
        _detectionAssembler = null;
        _detectionPortName = null;
        _detectionStart = null;

        // Reset backoff for future reconnection attempts
        _backoff = _options.InitialBackoff;
    }

    private void OnNormalPacket(byte[] packet)
    {
        _lastPacketTime = _currentNow;
        PacketReceived?.Invoke(packet);
    }

    private void CloseDetectionConnection()
    {
        _detectionConnection?.Dispose();
        _detectionConnection = null;
        _detectionAssembler = null;
        _detectionPortName = null;
        _detectionStart = null;
    }

    private void ScheduleRetry(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
        // Use current backoff for this wait, then double for next failure
        _waitUntil = now + _backoff;
        _backoff = (_backoff * 2) > _options.MaxBackoff ? _options.MaxBackoff : _backoff * 2;
    }

    #endregion
}
