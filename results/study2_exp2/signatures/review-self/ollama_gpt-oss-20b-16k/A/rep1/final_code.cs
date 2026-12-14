using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Serial connection that can be read in a polling fashion.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns all bytes that have arrived since the last call.
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides serial port names and attempts to open them.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the specified port at 9600 baud.
    /// Returns <c>null</c> if the port cannot be opened (e.g. busy).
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
/// Manages detection, connection, and reconnection of an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private readonly PacketAssembler _assembler = new();

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPortName;
    private ISerialConnection? _connection;
    private TimeSpan? _detectionStart;
    private TimeSpan? _waitingUntil;
    private TimeSpan _currentBackoff;
    private readonly List<string> _portNames = new();
    private int _currentPortIndex;
    private string? _currentPortName;
    private bool _portListReady;
    private TimeSpan _lastPacketTime;
    private TimeSpan _currentTime;
    private bool _isWarningVisible;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
        _assembler.PacketReceived += OnAssemblerPacketReceived;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPortName;
    public bool IsWarningVisible => _isWarningVisible;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the state machine.  <paramref name="now"/> is a monotonic time
    /// that never decreases.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));
        _currentTime = now;

        // State machine
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection();
                break;

            case ConnectionState.Detecting:
                HandleDetection(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleWaiting(now);
                break;
        }

        // After state machine actions, evaluate warning visibility
        // Warning is shown when not connected or silent.
        if (_state == ConnectionState.Connected)
        {
            if (_lastPacketTime == default || now - _lastPacketTime > _options.SilenceTimeout)
            {
                // Treat silence as connection loss
                CloseConnection();
                TransitionToWaiting(now);
            }
        }
        _isWarningVisible = _state != ConnectionState.Connected;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseConnection();
        _assembler.PacketReceived -= OnAssemblerPacketReceived;
    }

    #region Private Helpers

    private void StartDetection()
    {
        _state = ConnectionState.Detecting;
        _currentBackoff = _options.InitialBackoff;
        _waitingUntil = null;
        _portListReady = false;
        _currentPortIndex = 0;
        _connectedPortName = null;
        _lastPacketTime = default;
        _detectionStart = null;
        _currentPortName = null;
        _connection = null;
    }

    private void HandleDetection(TimeSpan now)
    {
        // Ensure port list is loaded
        if (!_portListReady)
        {
            _portNames.Clear();
            foreach (var n in _provider.GetPortNames())
                _portNames.Add(n);
            _portListReady = true;
            _currentPortIndex = 0;
        }

        // If no connection yet, try to open next port
        if (_connection == null)
        {
            if (_currentPortIndex >= _portNames.Count)
            {
                // No ports left to try in this detection cycle
                TransitionToWaiting(now);
                return;
            }

            _currentPortName = _portNames[_currentPortIndex];
            var conn = _provider.TryOpen(_currentPortName);
            if (conn == null)
            {
                // Failed to open; move to next port
                _currentPortIndex++;
                return;
            }

            _connection = conn;
            _detectionStart = now;
        }

        // Read from the open connection
        ReadAndFeed(now);

        // Check detection window expiry
        if (_detectionStart.HasValue &&
            now - _detectionStart.Value > _options.DetectWindow)
        {
            // This port failed detection; close and try next
            CloseConnection();
            _currentPortIndex++;
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        // Read and feed data
        ReadAndFeed(now);
    }

    private void HandleWaiting(TimeSpan now)
    {
        if (_waitingUntil.HasValue && now >= _waitingUntil.Value)
        {
            // Restart detection after backoff
            StartDetection();
        }
    }

    private void ReadAndFeed(TimeSpan now)
    {
        if (_connection == null) return;

        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0)
                _assembler.Feed(data);
        }
        catch (IOException)
        {
            // I/O error indicates loss or port removal
            if (_state == ConnectionState.Connected)
            {
                CloseConnection();
                TransitionToWaiting(now);
            }
            else if (_state == ConnectionState.Detecting)
            {
                CloseConnection();
                // Continue to next port without backoff
                _currentPortIndex++;
            }
        }
    }

    private void CloseConnection()
    {
        if (_connection != null)
        {
            try { _connection.Dispose(); } catch { }
            _connection = null;
        }
        _connectedPortName = null;
        _detectionStart = null;
        _currentPortName = null;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _waitingUntil = now + _currentBackoff;
        // Double backoff for next failure
        var doubled = TimeSpan.FromTicks(_currentBackoff.Ticks * 2);
        _currentBackoff = TimeSpan.FromTicks(Math.Min(doubled.Ticks, _options.MaxBackoff.Ticks));
        CloseConnection();
        _portListReady = false;
        _currentPortIndex = 0;
        _connectedPortName = null;
        _lastPacketTime = default;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        // Called synchronously during Feed()
        if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _currentTime;
            PacketReceived?.Invoke(packet);
        }
        else if (_state == ConnectionState.Detecting && _connection != null)
        {
            // Packet during detection = success
            _state = ConnectionState.Connected;
            _connectedPortName = _currentPortName;
            _lastPacketTime = _currentTime;
            // Reset backoff after successful detection
            _currentBackoff = _options.InitialBackoff;
        }
    }

    #endregion
}
