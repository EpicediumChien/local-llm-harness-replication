using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Interface for an opened serial connection.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Bytes received since the previous call (empty array if none).
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provider for serial port names and opening ports.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    /// <summary>
    /// Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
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

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private string? _currentPortName;
    private TimeSpan _detectionStart;
    private TimeSpan _backoffEnd;
    private TimeSpan _backoffDuration;
    private TimeSpan _lastPacketTime;
    private TimeSpan _currentTickTime;

    private List<string> _portNames = new();
    private int _portIndex;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _backoffDuration = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                BeginDetection(now);
                break;

            case ConnectionState.Detecting:
                DetectInProgress(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleWaiting(now);
                break;
        }
    }

    public void Dispose()
    {
        CloseConnection();
    }

    private void BeginDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _portNames = _provider.GetPortNames()
                               .OrderBy(n => n, StringComparer.Ordinal)
                               .ToList();
        _portIndex = 0;
        _detectionStart = now;
        TryOpenNextPort();
    }

    private void DetectInProgress(TimeSpan now)
    {
        if (_connection == null)
        {
            // No port opened yet – try next one
            TryOpenNextPort();
        }
        else
        {
            // Read whatever is available
            ReadAndFeed(now);

            // If still detecting and detection window expired, try next port
            if (_state == ConnectionState.Detecting &&
                now - _detectionStart > _options.DetectWindow)
            {
                CloseConnection();
                TryOpenNextPort();
            }
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        // Read and feed
        try
        {
            ReadAndFeed(now);
        }
        catch (IOException)
        {
            // Device removed
            PrepareWaiting(now);
            return;
        }

        // Check silence timeout
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            PrepareWaiting(now);
        }
    }

    private void HandleWaiting(TimeSpan now)
    {
        if (now >= _backoffEnd)
        {
            BeginDetection(now);
        }
    }

    private void ReadAndFeed(TimeSpan now)
    {
        if (_connection == null) return;
        byte[] data = _connection.ReadAvailable();
        if (data.Length == 0) return;
        _assembler?.Feed(data);
    }

    private void TryOpenNextPort()
    {
        while (_portIndex < _portNames.Count)
        {
            string portName = _portNames[_portIndex++];
            ISerialConnection? conn = _provider.TryOpen(portName);
            if (conn == null)
                continue; // try next

            try
            {
                _connection = conn;
                _currentPortName = portName;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnPacketReceived;
                _detectionStart = _currentTickTime;
                // Read any data immediately
                ReadAndFeed(_currentTickTime);
                return;
            }
            catch (IOException)
            {
                conn.Dispose();
                // try next port
            }
        }

        // All ports exhausted – start backoff
        PrepareWaiting(_currentTickTime);
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = _currentTickTime;
        if (_state == ConnectionState.Detecting)
        {
            _connectedPort = _currentPortName;
            _state = ConnectionState.Connected;
            _backoffDuration = _options.InitialBackoff; // reset backoff on success
            PacketReceived?.Invoke(packet);
        }
        else if (_state == ConnectionState.Connected)
        {
            PacketReceived?.Invoke(packet);
        }
    }

    private void PrepareWaiting(TimeSpan now)
    {
        CloseConnection();
        _state = ConnectionState.WaitingToRetry;
        _backoffEnd = now + _backoffDuration;
        // Double backoff, capped at MaxBackoff
        _backoffDuration = TimeSpan.FromTicks(
            Math.Min(_backoffDuration.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void CloseConnection()
    {
        _assembler?.PacketReceived -= OnPacketReceived;
        _assembler = null;
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
        _currentPortName = null;
    }
}
