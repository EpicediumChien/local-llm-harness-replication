using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents an open serial connection that can be read from.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Bytes received since the previous call (empty array if none).
    /// Throws System.IO.IOException if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides a list of serial port names and a way to open a port at 9600 baud.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    /// <summary>
    /// Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options for the <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection, reconnection, and packet forwarding for an IMU.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ISerialConnection? _connection;
    private string? _connectedPort;
    private PacketAssembler? _assembler;
    private ConnectionState _state = ConnectionState.NotStarted;
    private TimeSpan? _detectionStart;
    private bool _detectionJustStarted;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _backoff;
    private TimeSpan _waitUntil;
    private bool _warningVisible;
    private TimeSpan _currentTickTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = TimeSpan.Zero;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _warningVisible;
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the internal state machine. <paramref name="now"/> is a monotonic
    /// timestamp that is guaranteed to be non‑decreasing between calls.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                Detect(now);
                break;

            case ConnectionState.Connected:
                MonitorConnection(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleRetry(now);
                break;
        }

        // Update warning visibility
        if (_state == ConnectionState.Connected)
        {
            if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
                _warningVisible = true;
            else
                _warningVisible = false;
        }
        else
        {
            _warningVisible = true;
        }
    }

    public void Dispose()
    {
        DisposeCurrentConnection();
        _state = ConnectionState.NotStarted;
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectionStart = now;
        _detectionJustStarted = true;
    }

    private void Detect(TimeSpan now)
    {
        if (_detectionJustStarted)
        {
            _detectionJustStarted = false;
            return;
        }

        foreach (var port in GetSortedPorts())
        {
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
                if (conn == null) continue;
            }
            catch
            {
                // Opening failed; skip this port.
                continue;
            }

            try
            {
                var assembler = new PacketAssembler();
                bool packetFound = false;
                assembler.PacketReceived += _ => packetFound = true;

                var data = conn.ReadAvailable();
                assembler.Feed(data);

                if (packetFound)
                {
                    // Successful detection.
                    DisposeCurrentConnection();
                    _connection = conn;
                    _connectedPort = port;
                    _assembler = assembler;
                    AttachPacketHandler();
                    _state = ConnectionState.Connected;
                    _lastPacketTime = now;
                    _backoff = TimeSpan.Zero; // reset backoff on success
                    return;
                }
            }
            catch (IOException)
            {
                // Read error during detection; treat as failure.
            }

            conn?.Dispose();
        }

        // No port succeeded.
        TransitionToWaiting(now);
    }

    private void MonitorConnection(TimeSpan now)
    {
        if (_connection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        // Check for silence timeout.
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            LoseConnection(now);
            return;
        }

        try
        {
            var data = _connection.ReadAvailable();
            _assembler?.Feed(data);
        }
        catch (IOException)
        {
            LoseConnection(now);
        }
    }

    private void HandleRetry(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            StartDetection(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        DisposeCurrentConnection();
        _state = ConnectionState.WaitingToRetry;
        _detectionStart = null;
        _lastPacketTime = null;

        // Double backoff if already in progress, capped at MaxBackoff.
        var nextBackoff = _backoff == TimeSpan.Zero
            ? _options.InitialBackoff
            : _backoff * 2;

        if (nextBackoff > _options.MaxBackoff)
            nextBackoff = _options.MaxBackoff;

        _backoff = nextBackoff;
        _waitUntil = now + _backoff;
    }

    private void LoseConnection(TimeSpan now)
    {
        DisposeCurrentConnection();
        _state = ConnectionState.WaitingToRetry;
        _backoff = _options.InitialBackoff;
        _waitUntil = now + _backoff;
    }

    private void DisposeCurrentConnection()
    {
        _assembler = null; // PacketAssembler has no Dispose
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
    }

    private void AttachPacketHandler()
    {
        if (_assembler == null) return;
        _assembler.PacketReceived += p =>
        {
            // Use the tick timestamp at the time of packet reception.
            _lastPacketTime = _currentTickTime;
            PacketReceived?.Invoke(p);
        };
    }

    private IEnumerable<string> GetSortedPorts() => _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal);
}
