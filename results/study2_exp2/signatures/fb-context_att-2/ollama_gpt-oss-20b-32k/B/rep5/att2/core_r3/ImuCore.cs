using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a connection to a serial port. Implements IDisposable.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes that are available on the port since the previous call.
    /// Returns an empty array if no data is available.
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides a list of serial port names and can open a port at 9600 baud.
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
/// Current state of the connection manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options controlling detection and reconnection timing.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection, connection, and reconnection of an IMU on a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private readonly PacketAssembler _assembler = new();

    private ConnectionState _state = ConnectionState.NotStarted;
    private ISerialConnection? _connection;
    private string? _currentPortName;
    private string? _connectedPort;
    private TimeSpan? _detectionStart; // time when current port was opened for detection
    private TimeSpan? _backoffUntil;
    private TimeSpan _backoffDuration;
    private int _portIndex;
    private IReadOnlyList<string> _sortedPorts = Array.Empty<string>();
    private TimeSpan? _lastPacketTime;
    private readonly Queue<byte[]> _packetQueue = new();

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _assembler.PacketReceived += OnAssemblerPacket;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    private void OnAssemblerPacket(byte[] packet)
    {
        _packetQueue.Enqueue(packet);
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // First tick starts detection.
                _state = ConnectionState.Detecting;
                _sortedPorts = _provider.GetPortNames().OrderBy(s => s).ToList();
                _portIndex = 0;
                _backoffDuration = _options.InitialBackoff;
                // Immediately start detection in the same tick.
                DetectLoop(now);
                break;

            case ConnectionState.Detecting:
                DetectLoop(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (_backoffUntil.HasValue && now >= _backoffUntil.Value)
                {
                    // Backoff finished, restart detection in the same tick.
                    _state = ConnectionState.Detecting;
                    _portIndex = 0;
                    DetectLoop(now);
                }
                break;
        }
    }

    private void DetectLoop(TimeSpan now)
    {
        while (true)
        {
            if (_connection == null)
            {
                if (_portIndex >= _sortedPorts.Count)
                {
                    // All ports tried – schedule backoff and exit.
                    ScheduleBackoff(now);
                    return;
                }

                string port = _sortedPorts[_portIndex];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // Opening failed – move to next port.
                    _portIndex++;
                    continue;
                }

                _connection = conn;
                _currentPortName = port;
                _detectionStart = now;

                // Read any data that may already be available.
                try
                {
                    var data = _connection.ReadAvailable();
                    if (data.Length > 0) _assembler.Feed(data);
                }
                catch (IOException)
                {
                    DisposeConnection();
                    _portIndex++;
                    continue;
                }
            }

            // Read from the currently opened port.
            try
            {
                var data = _connection.ReadAvailable();
                if (data.Length > 0) _assembler.Feed(data);
            }
            catch (IOException)
            {
                DisposeConnection();
                _portIndex++;
                continue;
            }

            if (_packetQueue.Count > 0)
            {
                // First valid packet received – success.
                TransitionToConnected(now);
                return;
            }

            // Check if detection window expired.
            if (_detectionStart.HasValue &&
                now - _detectionStart.Value > _options.DetectWindow)
            {
                DisposeConnection();
                _portIndex++;
                continue; // try next port
            }

            // No packet yet and still within detection window – stay in Detecting.
            return;
        }
    }

    private void TransitionToConnected(TimeSpan now)
    {
        _state = ConnectionState.Connected;
        _connectedPort = _currentPortName;
        _lastPacketTime = now;
        // Emit any packets that were queued during detection.
        while (_packetQueue.Count > 0)
        {
            var pkt = _packetQueue.Dequeue();
            _lastPacketTime = now;
            PacketReceived?.Invoke(pkt);
        }
        // Reset backoff for future failures.
        _backoffDuration = _options.InitialBackoff;
    }

    private void HandleConnected(TimeSpan now)
    {
        // Read any incoming data.
        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0) _assembler.Feed(data);
        }
        catch (IOException)
        {
            // Connection lost due to I/O error.
            OnConnectionLost(now);
            return;
        }

        // Emit any packets that arrived this tick.
        while (_packetQueue.Count > 0)
        {
            var pkt = _packetQueue.Dequeue();
            _lastPacketTime = now;
            PacketReceived?.Invoke(pkt);
        }

        // Check for silence timeout.
        if (_lastPacketTime.HasValue &&
            now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            OnConnectionLost(now);
        }
    }

    private void OnConnectionLost(TimeSpan now)
    {
        DisposeConnection();
        _connectedPort = null;
        _lastPacketTime = null;
        // Schedule backoff before retrying detection.
        ScheduleBackoff(now);
    }

    private void ScheduleBackoff(TimeSpan now)
    {
        _backoffUntil = now + _backoffDuration;
        // Double backoff for next failure, capped at MaxBackoff.
        _backoffDuration = TimeSpan.FromTicks(
            Math.Min(_backoffDuration.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
        // Reset for next detection attempt.
        _portIndex = 0;
        _detectionStart = null;
    }

    private void DisposeConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _currentPortName = null;
        _detectionStart = null;
    }

    public void Dispose()
    {
        DisposeConnection();
    }
}
