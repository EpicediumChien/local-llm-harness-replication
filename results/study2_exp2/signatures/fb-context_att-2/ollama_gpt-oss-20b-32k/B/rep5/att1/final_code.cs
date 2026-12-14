using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can read available bytes from the device.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns all bytes available for reading since the previous call.
    /// </summary>
    /// <returns>Bytes read from the device. An empty array if nothing is available.</returns>
    /// <exception cref="IOException">Thrown if the device has been removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides available serial port names and attempts to open a port.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all available serial ports.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the specified port at 9600 baud.
    /// </summary>
    /// <param name="portName">The name of the port to open.</param>
    /// <returns>A connection if the port could be opened; otherwise <c>null</c>.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// The state of the connection manager.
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
/// Manages connection to an IMU device over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    private TimeSpan _lastPacketTime;   // last packet time when connected
    private TimeSpan _detectStartTime;  // time current port was opened
    private TimeSpan _nextRetryTime;   // when to retry after a failure
    private TimeSpan _backoff = TimeSpan.Zero;

    // ports sorted ascending
    private List<string> _sortedPorts = new();
    private int _currentPortIndex = 0;

    // true if the next successful open will be the first port in a detection cycle
    private bool _firstPortInCycle = true;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                BeginDetection(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                    BeginDetection(now);
                break;
            case ConnectionState.Detecting:
                ProcessDetecting(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
        }
    }

    public void Dispose()
    {
        CloseConnection();
        _state = ConnectionState.NotStarted;
    }

    #region Detection / Connection logic

    private void BeginDetection(TimeSpan now)
    {
        CloseConnection();
        _sortedPorts = new List<string>(_provider.GetPortNames());
        _sortedPorts.Sort(StringComparer.Ordinal);
        _currentPortIndex = 0;
        _firstPortInCycle = true;
        _state = ConnectionState.Detecting;
    }

    private void ProcessDetecting(TimeSpan now)
    {
        // If we don't have a connection yet, try to open the next port
        if (_connection == null)
        {
            if (!TryNextPort(now))
            {
                // All ports tried or none succeeded in this detection window
                TransitionToWaiting(now);
            }
            return;
        }

        // We have an open port; read any available data
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                bool packetFound = false;
                void OnPacket(byte[] pkt) => packetFound = true;
                _assembler!.PacketReceived += OnPacket;
                _assembler.Feed(data);
                _assembler.PacketReceived -= OnPacket;

                if (packetFound)
                {
                    // Packet received within detection window
                    _state = ConnectionState.Connected;
                    _lastPacketTime = now;
                }
            }
        }
        catch (IOException)
        {
            // Port removed during detection
            CloseConnection();
            if (!TryNextPort(now))
                TransitionToWaiting(now);
            return;
        }

        // If detection window expired for current port, try next port
        if (now - _detectStartTime > _options.DetectWindow)
        {
            CloseConnection();
            if (!TryNextPort(now))
                TransitionToWaiting(now);
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                bool packetFound = false;
                void OnPacket(byte[] pkt) => packetFound = true;
                _assembler!.PacketReceived += OnPacket;
                _assembler.Feed(data);
                _assembler.PacketReceived -= OnPacket;

                if (packetFound)
                {
                    _lastPacketTime = now;
                }
            }
        }
        catch (IOException)
        {
            CloseConnection();
            TransitionToWaiting(now);
            return;
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            CloseConnection();
            TransitionToWaiting(now);
        }
    }

    private bool TryNextPort(TimeSpan now)
    {
        while (_currentPortIndex < _sortedPorts.Count)
        {
            string port = _sortedPorts[_currentPortIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
                continue; // try next port

            // Successful open
            _connection = conn;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnAssemblerPacket;
            _detectStartTime = now;
            _connectedPort = port;

            // If this is not the first port of the detection cycle, read immediately
            if (!_firstPortInCycle)
            {
                try
                {
                    byte[] data = _connection.ReadAvailable();
                    if (data.Length > 0)
                    {
                        bool packetFound = false;
                        void OnPacket(byte[] pkt) => packetFound = true;
                        _assembler!.PacketReceived += OnPacket;
                        _assembler.Feed(data);
                        _assembler.PacketReceived -= OnPacket;

                        if (packetFound)
                        {
                            _state = ConnectionState.Connected;
                            _lastPacketTime = now;
                        }
                    }
                }
                catch (IOException)
                {
                    // Reading failed; treat as detection failure
                    CloseConnection();
                    continue;
                }
            }

            // Mark that first port has been attempted in this cycle
            _firstPortInCycle = false;

            // If we connected during immediate read, state is already Connected
            return true;
        }

        // No more ports to try
        return false;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseConnection();
        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void CloseConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnAssemblerPacket;
            _assembler = null;
        }
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
        _connectedPort = null;
    }

    private void OnAssemblerPacket(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }

    #endregion
}
