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
    private string? _connectedPort;
    private TimeSpan _nextTickTime;
    private TimeSpan _backoffTime;
    private bool _isWarningVisible;
    private PacketAssembler _packetAssembler;
    private ConnectionState _state;
    private TimeSpan _lastDataReceivedTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _state = ConnectionState.NotStarted;
        _isWarningVisible = true;
        _backoffTime = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;

    public event Action<byte[]>? PacketReceived;

    private void OnPacketReceived(byte[] packet)
    {
        _isWarningVisible = false;
        PacketReceived?.Invoke(packet);
    }

    public void Tick(TimeSpan now)
    {
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _nextTickTime = now + _options.DetectWindow;
        }

        if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextTickTime)
            {
                _nextTickTime = now + _options.DetectWindow;
                foreach (var port in _provider.GetPortNames().OrderBy(p => p))
                {
                    _connection = _provider.TryOpen(port);
                    if (_connection != null)
                    {
                        _connectedPort = port;
                        _state = ConnectionState.Connected;
                        _isWarningVisible = false;
                        _lastDataReceivedTime = now;
                        break;
                    }
                }
                if (_state == ConnectionState.Detecting)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextTickTime = now + _backoffTime;
                    _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
                    _isWarningVisible = true;
                }
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            if (now >= _nextTickTime)
            {
                _nextTickTime = now + _options.SilenceTimeout;
                try
                {
                    byte[] data = _connection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    _lastDataReceivedTime = now;
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextTickTime = now + _backoffTime;
                    _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
                    _isWarningVisible = true;
                }
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextTickTime)
            {
                _state = ConnectionState.Detecting;
                _nextTickTime = now + _options.DetectWindow;
                _backoffTime = _options.InitialBackoff;
            }
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
    }
}
