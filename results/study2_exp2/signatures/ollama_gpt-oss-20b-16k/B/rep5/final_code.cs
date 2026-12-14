using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can be disposed.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes currently available from the device.
    /// </summary>
    /// <returns>Array of bytes; empty if no data.</returns>
    /// <exception cref="IOException">Thrown when the device is removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Supplies serial port names and attempts to open them.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns all serial port names currently available.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a port at 9600 baud.
    /// </summary>
    /// <param name="portName">The port to open.</param>
    /// <returns>An opened connection or null if it cannot be opened.</returns>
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
/// Manages the IMU serial connection.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private string? _connectedPort;

    // Detection state
    private IReadOnlyList<string> _portList = Array.Empty<string>();
    private int _detectionIndex;
    private TimeSpan? _detectionStart;

    // Waiting state
    private TimeSpan? _waitStart;
    private TimeSpan _currentBackoff = TimeSpan.Zero;

    // Packet timing
    private TimeSpan? _lastPacketTime;
    private TimeSpan _pendingTick;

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
    /// Advances the state machine to the specified time.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _pendingTick = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                HandleDetection(now);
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
    }

    private void StartDetection(TimeSpan now)
    {
        _portList = _provider.GetPortNames()
                             .OrderBy(p => p, StringComparer.Ordinal)
                             .ToArray();
        _detectionIndex = 0;
        _detectionStart = null;
        _connection = null;
        _assembler = null;
        _waitStart = null;
        _state = ConnectionState.Detecting;
        _currentBackoff = _options.InitialBackoff;
    }

    private void HandleDetection(TimeSpan now)
    {
        while (true)
        {
            // No more ports to try
            if (_detectionIndex >= _portList.Count)
            {
                TransitionToWaiting(now);
                return;
            }

            // Open next port if not already opened
            if (_connection == null)
            {
                string port = _portList[_detectionIndex];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    _detectionIndex++;
                    continue;
                }
                _connection = conn;
                _assembler = new PacketAssembler();
                _detectionStart = now;
            }

            // Read data from current port
            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                CloseCurrentConnection();
                _detectionIndex++;
                continue;
            }

            if (data.Length > 0)
            {
                bool found = false;
                byte[]? packet = null;
                void handler(byte[] p)
                {
                    found = true;
                    packet = p;
                }
                _assembler!.PacketReceived += handler;
                _assembler.Feed(data);
                _assembler.PacketReceived -= handler;

                if (found)
                {
                    // Successful detection
                    _connectedPort = _portList[_detectionIndex];
                    _lastPacketTime = now;
                    _assembler.PacketReceived += PacketAssemblerReceived;
                    _state = ConnectionState.Connected;
                    _currentBackoff = _options.InitialBackoff;
                    return;
                }
            }

            // Check detection window
            if (_detectionStart.HasValue && now - _detectionStart.Value >= _options.DetectWindow)
            {
                CloseCurrentConnection();
                _detectionIndex++;
                continue;
            }

            // Still detecting, exit loop
            return;
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            CloseCurrentConnection();
            TransitionToWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler!.Feed(data);
            // _lastPacketTime will be updated by PacketAssemblerReceived
        }

        // Silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            CloseCurrentConnection();
            TransitionToWaiting(now);
        }
    }

    private void HandleWaiting(TimeSpan now)
    {
        if (_waitStart.HasValue && now - _waitStart.Value >= _currentBackoff)
        {
            StartDetection(now);
            // Immediately attempt detection in the same tick
            HandleDetection(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        if (_waitStart.HasValue)
        {
            // Double backoff
            _currentBackoff = TimeSpan.FromTicks(
                Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        }
        else
        {
            _currentBackoff = _options.InitialBackoff;
        }

        _waitStart = now;
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    private void CloseCurrentConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
    }

    private void PacketAssemblerReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketTime = _pendingTick;
    }

    public void Dispose()
    {
        CloseCurrentConnection();
        _state = ConnectionState.NotStarted;
        _waitStart = null;
    }
}
