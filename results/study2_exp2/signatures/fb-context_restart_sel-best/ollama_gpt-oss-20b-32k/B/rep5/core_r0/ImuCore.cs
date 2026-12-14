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
    private TimeSpan _nextAttempt = TimeSpan.Zero;
    private TimeSpan _currentBackoff;
    private TimeSpan _lastPacketTime;
    private bool _disposed;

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

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                ProcessDetecting(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttempt)
                    StartDetection(now);
                break;
        }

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
        // Prepare a new detection scan
        _scanPorts = _provider.GetPortNames()
                               .OrderBy(p => p, StringComparer.Ordinal)
                               .ToList();
        _scanIndex = 0;
        AttemptOpenNextPort(now);
    }

    private void ProcessDetecting(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen, but guard
            AttemptOpenNextPort(now);
            return;
        }

        // Try to read from the port
        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Read error – treat as port failure
            CloseCurrentConnection();
            AttemptOpenNextPort(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler.Feed(data);
        }

        // Check detection timeout
        if (_detectStart.HasValue && now - _detectStart.Value > _options.DetectWindow)
        {
            // Current port failed detection window
            CloseCurrentConnection();
            AttemptOpenNextPort(now);
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen – reset to detection
            _state = ConnectionState.NotStarted;
            return;
        }

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            CloseCurrentConnection();
            _currentBackoff = _options.InitialBackoff;
            _nextAttempt = now + _currentBackoff;
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        if (data.Length > 0)
        {
            _assembler.Feed(data);
        }

        // Update last packet timestamp is handled in OnAssemblerPacketReceived
    }

    private void AttemptOpenNextPort(TimeSpan now)
    {
        while (_scanIndex < _scanPorts.Count)
        {
            string port = _scanPorts[_scanIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
            {
                // Port cannot be opened – try next immediately
                continue;
            }

            // Successful open
            _currentConnection = conn;
            _detectStart = now;
            _state = ConnectionState.Detecting;
            return;
        }

        // No ports left – schedule wait
        _currentBackoff = TimeSpan.FromTicks(Math.Min(
            _currentBackoff.Ticks * 2,
            _options.MaxBackoff.Ticks));
        _nextAttempt = now + _currentBackoff;
        _state = ConnectionState.WaitingToRetry;
    }

    private void CloseCurrentConnection()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _detectStart = null;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        if (_state != ConnectionState.Connected)
            return;

        // Packet received – record timestamp and propagate
        _lastPacketTime = TimeSpan.MaxValue; // we use a large value to avoid overflow
        // The caller will provide the actual timestamp via Tick.
        PacketReceived?.Invoke(packet);
    }

    #endregion
}
