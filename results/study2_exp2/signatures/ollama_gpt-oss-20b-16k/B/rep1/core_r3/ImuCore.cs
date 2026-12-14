using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can read available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all available bytes from the serial connection.
    /// </summary>
    /// <returns>Byte array of data that was available; may be empty.</returns>
    /// <exception cref="IOException">Thrown if the device has been removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides a list of serial port names and attempts to open them.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Gets the list of serial port names currently available.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Attempts to open the specified port at 9600 baud.
    /// </summary>
    /// <param name="portName">The name of the port to open.</param>
    /// <returns>An <see cref="ISerialConnection"/> if the port could be opened; otherwise <c>null</c>.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Enumerates the states of the connection manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options controlling the connection manager behaviour.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection and connection to an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private readonly List<string> _portsSorted = new();
    private readonly PacketAssembler _assembler = new();

    private ISerialConnection? _connection;
    private string? _currentPortName;

    private TimeSpan? _detectionStartTime;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _backoff;
    private TimeSpan _nextRetryTime;
    private int _currentPortIndex;
    private int _portAttemptCount; // retries for the same port in one detection cycle

    private TimeSpan _currentTickTime;

    public ConnectionState State { get; private set; } = ConnectionState.NotStarted;
    public string? ConnectedPort => State == ConnectionState.Connected ? _currentPortName : null;
    public bool IsWarningVisible => State != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;
        _assembler.PacketReceived += OnAssemblerPacketReceived;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        if (State == ConnectionState.Detecting)
        {
            TransitionToConnected();
            PacketReceived?.Invoke(packet);
        }
        else if (State == ConnectionState.Connected)
        {
            _lastPacketTime = _currentTickTime;
            PacketReceived?.Invoke(packet);
        }
    }

    private void TransitionToConnected()
    {
        State = ConnectionState.Connected;
        _backoff = _options.InitialBackoff;
        _lastPacketTime = _currentTickTime;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseConnection();
        State = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
        _backoff = DoubleBackoff(_backoff);
    }

    private void CloseConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _currentPortName = null;
    }

    private TimeSpan DoubleBackoff(TimeSpan current)
    {
        long doubled = current.Ticks * 2;
        return doubled <= _options.MaxBackoff.Ticks
            ? TimeSpan.FromTicks(doubled)
            : _options.MaxBackoff;
    }

    private void StartDetection(TimeSpan now)
    {
        _currentPortIndex = 0;
        _portAttemptCount = 0;
        MoveToNextPort(now);
    }

    private void MoveToNextPort(TimeSpan now)
    {
        CloseConnection();

        if (_portsSorted.Count == 0)
        {
            _portsSorted.AddRange(_provider.GetPortNames());
            _portsSorted.Sort(StringComparer.Ordinal);
        }

        while (true)
        {
            if (_currentPortIndex >= _portsSorted.Count)
                break;

            string portName = _portsSorted[_currentPortIndex];
            var conn = _provider.TryOpen(portName);
            if (conn != null)
            {
                _connection = conn;
                _currentPortName = portName;
                _detectionStartTime = now;
                State = ConnectionState.Detecting;
                _portAttemptCount = 0;
                return;
            }

            // Open failed; try again once for this port, then move to next
            if (_portAttemptCount < 1)
            {
                _portAttemptCount++;
                continue;
            }

            _currentPortIndex++;
            _portAttemptCount = 0;
        }

        TransitionToWaiting(now);
    }

    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;

        switch (State)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                // Immediately attempt detection in the same tick
                if (State == ConnectionState.Detecting)
                    HandleDetectionTick(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _portsSorted.Clear();
                    StartDetection(now);

                    if (State == ConnectionState.Detecting)
                        HandleDetectionTick(now);
                }
                break;

            case ConnectionState.Detecting:
                HandleDetectionTick(now);
                break;

            case ConnectionState.Connected:
                HandleConnectedTick(now);
                break;
        }
    }

    private void HandleDetectionTick(TimeSpan now)
    {
        if (_connection == null) return;

        while (State == ConnectionState.Detecting)
        {
            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                // Read error: try next port immediately
                MoveToNextPort(now);
                continue;
            }

            if (data.Length > 0)
            {
                _assembler.Feed(data);
                // PacketReceived handler may have switched to Connected
                if (State != ConnectionState.Detecting)
                    break;
            }

            if (_detectionStartTime.HasValue && now - _detectionStartTime.Value >= _options.DetectWindow)
            {
                // Timeout for this port
                MoveToNextPort(now);
                continue;
            }

            // No packet and still within window – wait for next Tick
            break;
        }
    }

    private void HandleConnectedTick(TimeSpan now)
    {
        if (_connection == null) return;

        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler.Feed(data);
            }
        }
        catch (IOException)
        {
            TransitionToWaiting(now);
            return;
        }

        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
        {
            TransitionToWaiting(now);
        }
    }

    public void Dispose()
    {
        CloseConnection();
        _assembler.PacketReceived -= OnAssemblerPacketReceived;
    }
}
