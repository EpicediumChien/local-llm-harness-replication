using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private TimeSpan _nextTickTime;
    private TimeSpan _backoffTime;
    private bool _isWarningVisible;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
    }

    public ConnectionState State { get => _state; private set => _state = value; }
    public string? ConnectedPort { get => _connectedPort; private set => _connectedPort = value; }
    public bool IsWarningVisible { get => _isWarningVisible; private set => _isWarningVisible = value; }
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                _nextTickTime = now + _options.DetectWindow;
                _backoffTime = _options.InitialBackoff;
                _isWarningVisible = true;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextTickTime)
                {
                    TryConnect(now);
                }
                break;

            case ConnectionState.Connected:
                if (now - _lastPacketTime > _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextTickTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                    _isWarningVisible = true;
                }
                else
                {
                    ReadFromConnection();
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextTickTime)
                {
                    RetryConnection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _packetAssembler.PacketReceived -= OnPacketReceived;
    }

    private void TryConnect(TimeSpan now)
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection != null)
            {
                _currentConnection = connection;
                _connectedPort = portName;
                _lastPacketTime = now;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                return;
            }
        }

        _nextTickTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _state = ConnectionState.WaitingToRetry;
        _isWarningVisible = true;
    }
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection != null)
            {
                _currentConnection = connection;
                _connectedPort = portName;
                _lastPacketTime = now;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                return;
            }
        }

        _nextTickTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _state = ConnectionState.WaitingToRetry;
        _isWarningVisible = true;
    }

    private void ReadFromConnection()
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _lastPacketTime = TimeSpan.Zero;
                _packetAssembler.Feed(data);
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = TimeSpan.Zero + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection?.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }
    }
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _lastPacketTime = TimeSpan.Zero;
                _packetAssembler.Feed(data);
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = TimeSpan.Zero + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection?.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
