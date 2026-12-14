using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public interface ISerialConnection : IDisposable
{
    // Bytes received since the previous call (empty array if none).
    // Throws System.IO.IOException if the device has been removed.
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    // Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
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
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler;
    private ConnectionState _state;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _state = ConnectionState.NotStarted;
        _nextRetryTime = TimeSpan.Zero;
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _isWarningVisible = true;
            DetectPort(now);
        }
        else if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
            }
            else if (_connection != null)
            {
                try
                {
                    byte[] data = _connection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    if (_packetAssembler.PacketReceived != null)
                    {
                        _state = ConnectionState.Connected;
                        _isWarningVisible = false;
                        _connectedPort = _provider.GetPortNames().FirstOrDefault(p => _provider.TryOpen(p) == _connection);
                    }
                }
                catch (IOException)
                {
                    _connection.Dispose();
                    _connection = null;
                }
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            try
            {
                byte[] data = _connection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (_packetAssembler.PacketReceived == null)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoff;
                    _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                    _isWarningVisible = true;
                }
            }
            catch (IOException)
            {
                _connection.Dispose();
                _connection = null;
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                _isWarningVisible = true;
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _isWarningVisible = true;
                DetectPort(now);
                _backoff = _options.InitialBackoff;
            }
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (string portName in _provider.GetPortNames().OrderBy(p => p))
        {
            _connection = _provider.TryOpen(portName);
            if (_connection != null)
            {
                _nextRetryTime = now + _options.DetectWindow;
                break;
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
