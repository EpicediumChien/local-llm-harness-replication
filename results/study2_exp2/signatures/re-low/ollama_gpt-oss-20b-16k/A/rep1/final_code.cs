using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents an open serial connection.  Implementations must expose data
/// available on the port and throw <see cref="IOException"/> when the device
/// is removed.  The connection should be released when no longer needed.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns all bytes that have arrived since the last call.  An empty
    /// array is returned if no data is available.  If the device has been
    /// removed, an <see cref="IOException"/> must be thrown.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides serial port names and attempts to open a port at 9600 baud.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns all available port names on the system.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the specified port at 9600 baud.  If the port cannot
    /// be opened (e.g. it is busy) or an error occurs during open, the
    /// method returns <c>null</c>.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// The current connection state of the manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options that control detection and reconnection behaviour.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// The main IMU connection manager.  It enumerates serial ports, detects
/// the IMU, keeps the connection alive and signals packet reception and
/// warning visibility to the UI.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private TimeSpan _backoff = TimeSpan.Zero;

    // Timing
    private TimeSpan _detectStart = TimeSpan.Zero;
    private TimeSpan _lastPacketTime = TimeSpan.Zero;
    private TimeSpan _retryTime = TimeSpan.Zero;

    // Detection helpers
    private readonly List<string> _portNames = new();
    private int _nextPortIndex = 0;

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
    }

    /// <summary>
    /// Advances the manager state machine.  The <paramref name="now"/> argument
    /// is a monotonic time stamp in a consistent time base.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                InitializeDetection(now);
                break;
            case ConnectionState.Detecting:
                RunDetection(now);
                break;
            case ConnectionState.Connected:
                RunConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                RunRetryWait(now);
                break;
        }
    }

    #region State Machine

    private void InitializeDetection(TimeSpan now)
    {
        _portNames.Clear();
        _portNames.AddRange(_provider.GetPortNames());
        _nextPortIndex = 0;
        _backoff = _options.InitialBackoff;
        TransitionToDetecting(now);
    }

    private void TransitionToDetecting(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectStart = now;
        _lastPacketTime = now; // reset
        _isWarningVisible = false;
    }

    private void RunDetection(TimeSpan now)
    {
        // If no port currently being probed, try the next one
        if (_connection == null && _nextPortIndex < _portNames.Count)
        {
            var port = _portNames[_nextPortIndex++];
            var conn = _provider.TryOpen(port);
            if (conn != null)
            {
                _connection = conn;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnAssemblerPacket;
                // read immediately in case bytes are already buffered
                ReadAndFeed();
                _detectStart = now;
                return;
            }
            // if open failed, try next immediately
            RunDetection(now); // recurse
            return;
        }

        // If still no connection, and all ports exhausted, schedule retry
        if (_connection == null)
        {
            StartRetry(now);
            return;
        }

        // We have a connection open.  Check for detection timeout
        if (now - _detectStart > _options.DetectWindow)
        {
            // No valid packet within window => not IMU
            CleanupConnection();
            StartRetry(now);
            return;
        }

        // Read available data
        ReadAndFeed();
    }

    private void RunConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            // Unexpected: no connection, fall back
            StartRetry(now);
            return;
        }

        // Read and feed assembler
        try
        {
            ReadAndFeed();
        }
        catch (IOException)
        {
            // Device removed
            HandleConnectionLost(now);
            return;
        }

        // Silence detection
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _isWarningVisible = true;
            // Stay in Connected state; warning will be cleared on next packet
        }
        else
        {
            _isWarningVisible = false;
        }
    }

    private void RunRetryWait(TimeSpan now)
    {
        if (now >= _retryTime)
        {
            // Reset detection
            _nextPortIndex = 0;
            TransitionToDetecting(now);
        }
    }

    #endregion

    #region Helpers

    private void ReadAndFeed()
    {
        if (_connection == null || _assembler == null) return;
        var data = _connection.ReadAvailable();
        if (data.Length > 0)
        {
            _assembler.Feed(data);
            _lastPacketTime = _detectStart; // will be updated on packet receive
        }
    }

    private void OnAssemblerPacket(byte[] packet)
    {
        // First valid packet during detection
        if (_state == ConnectionState.Detecting)
        {
            _connectedPort = _connection != null ? _connection.ToString() : null;
            _state = ConnectionState.Connected;
            _isWarningVisible = false;
            _lastPacketTime = _detectStart; // current time already set in Tick
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _detectStart; // update last packet time
            _isWarningVisible = false;
        }

        // Propagate to UI
        PacketReceived?.Invoke(packet);
    }

    private void CleanupConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnAssemblerPacket;
            _assembler = null;
        }
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
    }

    private void StartRetry(TimeSpan now)
    {
        CleanupConnection();
        _state = ConnectionState.WaitingToRetry;
        _retryTime = now + _backoff;
        // Double backoff for next failure, capped at MaxBackoff
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _isWarningVisible = false;
    }

    private void HandleConnectionLost(TimeSpan now)
    {
        CleanupConnection();
        _state = ConnectionState.WaitingToRetry;
        _retryTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _isWarningVisible = true;
    }

    #endregion

    public void Dispose()
    {
        CleanupConnection();
        _state = ConnectionState.NotStarted;
    }
}
