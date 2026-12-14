using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Imu.Core;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _nextTick;
    private TimeSpan _backoff = TimeSpan.Zero;
    private TimeSpan _lastDataReceived;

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
            _lastDataReceived = now;
        }

        if (now >= _nextTick)
        {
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
    }

    public void Dispose()
    {
        _connection?.Dispose();
    }

    private void DetectPort(TimeSpan now)
    {
        _isWarningVisible = true;
        _connectedPort = null;
        foreach (var port in _provider.GetPortNames())
        {
            _connection = _provider.TryOpen(port);
            if (_connection == null) continue;

            try
            {
                var bytes = _connection.ReadAvailable();
                _packetAssembler.Feed(bytes);
                if (_packetAssembler.PacketReceived != null)
                {
                    _state = ConnectionState.Connected;
                    _connectedPort = port;
                    _isWarningVisible = false;
                    _lastDataReceived = now;
                    _nextTick = now + _options.SilenceTimeout;
                    _backoff = _options.InitialBackoff;
                    return;
                }
            }
            catch (IOException)
            {
                _connection.Dispose();
                _connection = null;
            }
        }

        _state = ConnectionState.WaitingToRetry;
        _nextTick = now + _backoff;
        _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
    }

    private void CheckConnection(TimeSpan now)
    {
        if (now - _lastDataReceived >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTick = now + _backoff;
            _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
            _connection?.Dispose();
            _connection = null;
            _isWarningVisible = true;
        }
        else
        {
            try
            {
                var bytes = _connection!.ReadAvailable();
                _packetAssembler.Feed(bytes);
                if (bytes.Length > 0) _lastDataReceived = now;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextTick = now + _backoff;
                _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
                _connection?.Dispose();
                _connection = null;
                _isWarningVisible = true;
            }
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTick = now + _options.DetectWindow;
        _lastDataReceived = now;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
