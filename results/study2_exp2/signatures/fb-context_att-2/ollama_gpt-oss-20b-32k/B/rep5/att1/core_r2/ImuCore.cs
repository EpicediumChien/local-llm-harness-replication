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

    private IReadOnlyList<string> _sortedPorts = Array.Empty<string>();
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

        // Backoff initialisation
        if (_backoff == TimeSpan.Zero)
            _backoff = _options.InitialBackoff;

        _state = ConnectionState.Detecting;
    }

    private void ProcessDetecting(TimeSpan now)
    {
        if (_connection == null)
        {
            if (!TryNextPort(now))
            {
                // No more ports or all failed in this detection window
                TransitionToWaiting(now);
            }
            return;
        }

        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                bool packet = false;
                void OnPacket(byte[] pkt) => packet = true;
                _assembler!.PacketReceived += OnPacket;
                _assembler.Feed(data);
                _assembler.PacketReceived -= OnPacket;

                if (packet)
                {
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

        // If detection window expired for current port, move to next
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
                bool packet = false;
                void OnPacket(byte[] pkt) => packet = true;
                _assembler!.PacketReceived += OnPacket;
                _assembler.Feed(data);
                _assembler.PacketReceived -= OnPacket;

                if (packet)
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
                continue;

            // Open succeeded
            _connection = conn;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnAssemblerPacket;
            _detectStartTime = now;
            _connectedPort = port;

            // Read any initial data
            bool packet = false;
            try
            {
                byte[] data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    void OnPacket(byte[] pkt) => packet = true;
                    _assembler.PacketReceived += OnPacket;
                    _assembler.Feed(data);
                    _assembler.PacketReceived -= OnPacket;
                }
            }
            catch (IOException)
            {
                CloseConnection();
                continue;
            }

            if (packet)
            {
                _state = ConnectionState.Connected;
                _lastPacketTime = now;
            }
            else
            {
                _state = ConnectionState.Detecting;
            }
            return true;
        }
        return false;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseConnection();
        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
        // Double backoff for next attempt, capped at MaxBackoff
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
