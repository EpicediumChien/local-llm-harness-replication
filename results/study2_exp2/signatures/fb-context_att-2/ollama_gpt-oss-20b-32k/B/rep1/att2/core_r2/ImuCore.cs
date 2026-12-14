using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents an open serial connection. Implementations must expose the
/// raw data available on the port.  When the device is removed,
/// <c>ReadAvailable</c> throws <see cref="IOException"/>.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns all data that has become available since the last call.
    /// </summary>
    /// <exception cref="IOException">Thrown when the device is removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides available serial port names and the ability to open a port.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all serial ports currently present.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the port at 9600 baud. Returns <c>null</c> if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the connection manager.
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
/// Manages the IMU serial connection: detection, reconnection, and warning handling.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private PacketAssembler? _detectAssembler;

    private TimeSpan? _waitingUntil;
    private TimeSpan? _detectPortOpenTime;
    private TimeSpan? _lastPacketTime;

    private TimeSpan _currentBackoff;
    private List<string> _ports = new();
    private int _portIndex;
    private string? _currentPortName;
    private bool _detectPacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the internal state machine using the supplied monotonic time stamp.
    /// </summary>
    public void Tick(TimeSpan now)
    {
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
                if (_waitingUntil.HasValue && now >= _waitingUntil.Value)
                {
                    // reset waiting marker
                    _waitingUntil = null;
                    _state = ConnectionState.Detecting;
                    OpenNextPort(now);
                    HandleDetecting(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _assembler = null;
        _detectAssembler = null;
    }

    #region Detection

    private void StartDetection(TimeSpan now)
    {
        _ports = _provider.GetPortNames()
                          .OrderBy(p => p, StringComparer.Ordinal)
                          .ToList();
        _portIndex = 0;
        _state = ConnectionState.Detecting;
        OpenNextPort(now);
        HandleDetecting(now);
    }

    private void OpenNextPort(TimeSpan now)
    {
        // Dispose detection resources from previous attempt
        _detectAssembler?.Dispose();
        _detectAssembler = null;
        _detectPacketReceived = false;

        // Dispose previous connection if any
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentPortName = null;
        _detectPortOpenTime = null;

        while (_portIndex < _ports.Count)
        {
            string port = _ports[_portIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
                continue; // try next port

            _currentConnection = conn;
            _currentPortName = port;
            _detectPortOpenTime = now;

            _detectAssembler = new PacketAssembler();
            _detectAssembler.PacketReceived += DetectAssemblerPacketReceived;
            return;
        }

        // No port succeeded – start waiting
        StartWaiting(now);
    }

    private void DetectAssemblerPacketReceived(byte[] packet)
    {
        // Packet found – we can connect
        _detectPacketReceived = true;
    }

    private void HandleDetecting(TimeSpan now)
    {
        // Loop to handle failures or timeouts within the same tick
        while (true)
        {
            if (_currentConnection == null)
            {
                // No port open yet – try next
                OpenNextPort(now);
                if (_currentConnection == null) return; // no ports left
                continue;
            }

            // Check detection window
            if (_detectPortOpenTime.HasValue &&
                now - _detectPortOpenTime.Value > _options.DetectWindow)
            {
                // Timeout – try next port
                OpenNextPort(now);
                if (_currentConnection == null) return;
                continue;
            }

            // Read data if available
            byte[] data;
            try
            {
                data = _currentConnection.ReadAvailable();
            }
            catch (IOException)
            {
                // Device removed – try next port
                OpenNextPort(now);
                if (_currentConnection == null) return;
                continue;
            }

            if (data.Length > 0)
            {
                _detectAssembler?.Feed(data);
            }

            if (_detectPacketReceived)
            {
                TransitionToConnected(now);
                return;
            }

            // No data to process this tick
            break;
        }
    }

    private void TransitionToConnected(TimeSpan now)
    {
        // Clean up detection resources
        _detectAssembler?.Dispose();
        _detectAssembler = null;
        _detectPacketReceived = false;

        _connectedPort = _currentPortName;
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnAssemblerPacketReceived;
        _lastPacketTime = now;

        // Reset backoff after successful connection
        _currentBackoff = _options.InitialBackoff;

        _state = ConnectionState.Connected;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        // _lastPacketTime will be updated in HandleConnected when reading
    }

    #endregion

    #region Connected

    private void HandleConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen, but recover gracefully
            StartWaiting(now);
            return;
        }

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Device removed – start waiting
            StartWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
            _lastPacketTime = now;
        }

        // Silence detection
        if (_lastPacketTime.HasValue &&
            now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            StartWaiting(now);
        }
    }

    #endregion

    #region Waiting

    private void StartWaiting(TimeSpan now)
    {
        // Dispose current connection
        _currentConnection?.Dispose();
        _currentConnection = null;
        _connectedPort = null;
        _assembler = null;
        _lastPacketTime = null;
        _detectPortOpenTime = null;

        // Prepare backoff timer
        _waitingUntil = now + _currentBackoff;
        // Double backoff for next failure, capped at MaxBackoff
        _currentBackoff = TimeSpan.FromTicks(Math.Min(
            _currentBackoff.Ticks * 2,
            _options.MaxBackoff.Ticks));

        _state = ConnectionState.WaitingToRetry;
    }

    #endregion
}
