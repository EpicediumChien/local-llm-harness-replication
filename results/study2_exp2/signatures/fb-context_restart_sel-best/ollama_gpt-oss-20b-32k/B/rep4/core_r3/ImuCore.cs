using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can be read from. Implementations
/// should release the underlying serial resource on Dispose.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes available from the serial port since the last call.
    /// Returns an empty array if nothing was received.
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides serial ports to be opened at 9600 baud. Implementations
/// should return <c>null</c> if the port cannot be opened.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all currently available serial ports.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the port with the specified name. Returns a
    /// connection or <c>null</c> if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// The current connection state.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options controlling detection and reconnection behaviour.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages automatic detection, connection and reconnection to an IMU
/// over a serial port. Clients call <see cref="Tick"/> with a monotonic
/// time to drive the state machine.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;

    // Active live connection and assembler
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection state
    private ISerialConnection? _detectionConnection;
    private PacketAssembler? _detectionAssembler;
    private string? _currentDetectionPort;
    private TimeSpan? _detectionStart;
    private List<string> _sortedPorts = new();
    private int _detectIndex;

    // Timing / backoff
    private TimeSpan? _lastPacketTime;
    private TimeSpan? _retryStart;
    private TimeSpan _currentBackoff;
    private bool _backoffInitialized;

    // Tick tracking for warning logic
    private TimeSpan _currentTickTime;
    private bool _isWarningVisible = true;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;

    /// <summary>
    /// Advances the state machine. <paramref name="now"/> must be a
    /// monotonic time value (e.g. elapsed time).
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                ProcessDetection(now); // Immediately process detection in the same tick
                break;
            case ConnectionState.Detecting:
                ProcessDetection(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                ProcessWaiting(now);
                break;
        }
        UpdateWarning(now);
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _detectionConnection?.Dispose();
    }

    #region Private helpers

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _sortedPorts = _provider.GetPortNames()
                                .OrderBy(p => p, StringComparer.Ordinal)
                                .ToList();
        _detectIndex = 0;
        _detectionConnection = null;
        _detectionAssembler = null;
        _currentDetectionPort = null;
        _detectionStart = null;
    }

    private void ProcessDetection(TimeSpan now)
    {
        if (_detectionConnection == null)
        {
            while (_detectIndex < _sortedPorts.Count)
            {
                var port = _sortedPorts[_detectIndex++];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                    continue; // try next

                // Setup detection
                _detectionConnection = conn;
                _detectionAssembler = new PacketAssembler();
                _detectionAssembler.PacketReceived += OnDetectionPacketReceived;
                _currentDetectionPort = port;
                _detectionStart = now;

                // Read immediately in same tick
                TryReadAndFeed(conn, _detectionAssembler, now);

                // If packet found, transition handled in event
                if (_state == ConnectionState.Connected)
                    return;

                // If window already expired, close and continue
                if (_detectionStart.HasValue &&
                    _detectionStart.Value + _options.DetectWindow < now)
                {
                    CloseDetection();
                    continue;
                }

                // No packet yet, wait for next tick
                return;
            }

            // No more ports
            TransitionToWaiting(now);
        }
        else
        {
            // Continue reading from current detection connection
            TryReadAndFeed(_detectionConnection, _detectionAssembler!, now);

            if (_detectionConnection == null)
            {
                // Failed during read; continue to next port in same tick
                ProcessDetection(now);
                return;
            }

            // If state changed to Connected due to event, just return
            if (_state == ConnectionState.Connected)
                return;

            // Check if window expired
            if (_detectionStart.HasValue &&
                _detectionStart.Value + _options.DetectWindow < now)
            {
                CloseDetection();
                ProcessDetection(now);
            }
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        try
        {
            var data = _connection!.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler!.Feed(data);
                // PacketReceived event updates _lastPacketTime via handler
            }
        }
        catch (IOException)
        {
            LostConnection(now);
            return;
        }

        // Silence timeout check
        if (_lastPacketTime.HasValue &&
            now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            LostConnection(now);
        }
    }

    private void ProcessWaiting(TimeSpan now)
    {
        if (_retryStart.HasValue && now - _retryStart.Value >= _currentBackoff)
        {
            StartDetection(now);
            // Immediately process detection in the same tick
            ProcessDetection(now);
        }
    }

    private void UpdateWarning(TimeSpan now)
    {
        if (_state != ConnectionState.Connected)
        {
            _isWarningVisible = true;
            return;
        }

        if (!_lastPacketTime.HasValue)
        {
            _isWarningVisible = true;
            return;
        }

        _isWarningVisible = now - _lastPacketTime.Value > _options.SilenceTimeout;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseDetection();
        _state = ConnectionState.WaitingToRetry;
        _retryStart = now;
        if (!_backoffInitialized)
        {
            _currentBackoff = _options.InitialBackoff;
            _backoffInitialized = true;
        }
        else
        {
            _currentBackoff = TimeSpan.FromTicks(Math.Min(
                _currentBackoff.Ticks * 2,
                _options.MaxBackoff.Ticks));
        }
    }

    private void LostConnection(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _lastPacketTime = null;
        _state = ConnectionState.WaitingToRetry;
        _retryStart = now;
        if (!_backoffInitialized)
        {
            _currentBackoff = _options.InitialBackoff;
            _backoffInitialized = true;
        }
        else
        {
            _currentBackoff = TimeSpan.FromTicks(Math.Min(
                _currentBackoff.Ticks * 2,
                _options.MaxBackoff.Ticks));
        }
    }

    private void CloseDetection()
    {
        if (_detectionAssembler != null)
        {
            _detectionAssembler.PacketReceived -= OnDetectionPacketReceived;
            _detectionAssembler = null;
        }
        _detectionConnection?.Dispose();
        _detectionConnection = null;
        _currentDetectionPort = null;
        _detectionStart = null;
    }

    private void TryReadAndFeed(ISerialConnection conn, PacketAssembler assembler, TimeSpan now)
    {
        byte[] data;
        try
        {
            data = conn.ReadAvailable();
        }
        catch (IOException)
        {
            // During detection, treat as failure and move to next port
            CloseDetection();
            return;
        }

        if (data.Length > 0)
        {
            assembler.Feed(data);
        }
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        // Transition to connected
        _connection = _detectionConnection!;
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnAssemblerPacketReceived;
        _connectedPort = _currentDetectionPort;
        _state = ConnectionState.Connected;

        // Set last packet time to current tick
        _lastPacketTime = _currentTickTime;

        // Clean detection state
        if (_detectionAssembler != null)
            _detectionAssembler.PacketReceived -= OnDetectionPacketReceived;
        _detectionAssembler = null;
        _detectionConnection = null;
        _currentDetectionPort = null;
        _detectionStart = null;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        // Forward to public event
        PacketReceived?.Invoke(packet);
        // Update last packet timestamp
        _lastPacketTime = _currentTickTime;
    }

    #endregion
}
