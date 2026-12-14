using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;
    private ISerialConnection? _currentConnection;
    private TimeSpan _nextTick;
    private TimeSpan _backoff;
    private PacketAssembler _packetAssembler = new PacketAssembler();

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler.PacketReceived += OnPacketReceived;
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
            _nextTick = now + _options.DetectWindow;
            _backoff = _options.InitialBackoff;
        }

        if (now < _nextTick) return;

        switch (_state)
        {
            case ConnectionState.Detecting:
                DetectPort(now);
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
        _currentConnection?.Dispose();
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection == null) continue;

            _currentConnection = connection;
            _connectedPort = portName;
            _state = ConnectionState.Connected;
            _isWarningVisible = false;
            _nextTick = now + _options.SilenceTimeout;
            _packetAssembler.Feed(connection.ReadAvailable());
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextTick = now + _backoff;
        _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
    }

    private void CheckConnection(TimeSpan now)
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _nextTick = now + _options.SilenceTimeout;
                _isWarningVisible = false;
            }
            else
            {
                _isWarningVisible = true;
                _state = ConnectionState.WaitingToRetry;
                _nextTick = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
            }
        }
        catch (IOException)
        {
            _isWarningVisible = true;
            _state = ConnectionState.WaitingToRetry;
            _nextTick = now + _backoff;
            _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _backoff = _options.InitialBackoff;
        _nextTick = now + _options.DetectWindow;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
