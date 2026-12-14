using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoff;
    private TimeSpan _lastPacketTime;
    private ConnectionState _state;
    private string? _connectedPort;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
        _packetAssembler.PacketReceived += OnPacketReceived;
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
            case ConnectionState.Detecting:
                ContinueDetection(now);
                break;
            case ConnectionState.Connected:
                CheckConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                RetryConnection(now);
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextRetryTime = now + _options.DetectWindow;
        _connectedPort = null;
        _lastPacketTime = now;
        _connection = null;
    }

    private void ContinueDetection(TimeSpan now)
    {
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }

        foreach (var port in _provider.GetPortNames())
        {
            _connection = _provider.TryOpen(port);
            if (_connection != null)
            {
                _connectedPort = port;
                break;
            }
        }

        if (_connection != null)
        {
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
        }
        else if (now >= _nextRetryTime)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            if (_backoff < _options.MaxBackoff)
            {
                _backoff = _backoff * 2;
            }
        }
    }

    private void CheckConnection(TimeSpan now)
    {
        if (_connection == null) return;

        try
        {
            byte[] data = _connection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (data.Length > 0)
            {
                _lastPacketTime = now;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
            _connection.Dispose();
            _connection = null;
        }

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
            _connection.Dispose();
            _connection = null;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        if (now >= _nextRetryTime)
        {
            _state = ConnectionState.Detecting;
            _backoff = _options.InitialBackoff;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
