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
    private TimeSpan _lastPacketTime;        // absolute time of last packet
    private TimeSpan _detectStartTime;       // absolute time detection started
    private TimeSpan _nextRetryTime;         // absolute time for next retry
    private TimeSpan _backoff = TimeSpan.Zero;
    private List<string> _sortedPorts = new();
    private int _currentPortIndex = 0;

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
                StartDetection(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    StartDetection(now);
                }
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

    // ---------------------------------------------------------------

    private void StartDetection(TimeSpan now)
    {
        CloseConnection();

        // Prepare port list
        _sortedPorts = new List<string>(_provider.GetPortNames());
        _sortedPorts.Sort(StringComparer.Ordinal);
        _currentPortIndex = 0;

        // Ensure backoff has a starting value
        if (_backoff == TimeSpan.Zero)
        {
            _backoff = _options.InitialBackoff;
        }

        _state = ConnectionState.Detecting;

        // Attempt to find a port that will produce a packet in the detection window
        if (!TryNextPort(now))
        {
            // No port found, go to waiting state
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            DoubleBackoff();
        }
    }

    private void ProcessDetecting(TimeSpan now)
    {
        if (_connection == null)
        {
            if (!TryNextPort(now))
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                DoubleBackoff();
            }
            return;
        }

        // Read and feed
        bool packetReceived = false;
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                var flag = false;
                void Handler(byte[] pkt) => flag = true;
                _assembler!.PacketReceived += Handler;
                _assembler.Feed(data);
                _assembler.PacketReceived -= Handler;
                packetReceived = flag;
            }
        }
        catch (IOException)
        {
            CloseConnection();
            if (!TryNextPort(now))
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                DoubleBackoff();
            }
            return;
        }

        if (packetReceived)
        {
            // First valid packet: connected
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            // _connectedPort already set
        }
        else
        {
            // Check detection window expiry
            if (now - _detectStartTime > _options.DetectWindow)
            {
                CloseConnection();
                if (!TryNextPort(now))
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoff;
                    DoubleBackoff();
                }
            }
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            DoubleBackoff();
            return;
        }

        bool packetReceived = false;
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                var flag = false;
                void Handler(byte[] pkt) => flag = true;
                _assembler!.PacketReceived += Handler;
                _assembler.Feed(data);
                _assembler.PacketReceived -= Handler;
                packetReceived = flag;
            }
        }
        catch (IOException)
        {
            CloseConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            DoubleBackoff();
            return;
        }

        if (packetReceived)
        {
            _lastPacketTime = now;
        }

        // Silence timeout check
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            CloseConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            DoubleBackoff();
        }
    }

    private bool TryNextPort(TimeSpan now)
    {
        CloseConnection();
        _currentPortIndex++;

        while (_currentPortIndex < _sortedPorts.Count)
        {
            string port = _sortedPorts[_currentPortIndex];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
            {
                _currentPortIndex++;
                continue;
            }

            // Open succeeded
            _connection = conn;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnAssemblerPacket;
            _detectStartTime = now;
            _connectedPort = port;

            // Read initial data (if any)
            bool packetReceived = false;
            try
            {
                byte[] data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    var flag = false;
                    void Handler(byte[] pkt) => flag = true;
                    _assembler.PacketReceived += Handler;
                    _assembler.Feed(data);
                    _assembler.PacketReceived -= Handler;
                    packetReceived = flag;
                }
            }
            catch (IOException)
            {
                CloseConnection();
                _currentPortIndex++;
                continue;
            }

            if (packetReceived)
            {
                _state = ConnectionState.Connected;
                _lastPacketTime = now;
                return true;
            }

            // No packet yet; stay in detecting with this port
            return true;
        }

        return false;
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

    private void DoubleBackoff()
    {
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }
}
