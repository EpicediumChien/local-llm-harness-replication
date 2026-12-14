using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastDataReceivedTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;
    private bool _isDetecting;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _backoffTime = _options.InitialBackoff;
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
                ContinueConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                ContinueRetry(now);
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _isDetecting = true;
        _nextRetryTime = now.Add(_options.DetectWindow);
        _backoffTime = _options.InitialBackoff;
    }

    private void ContinueDetection(TimeSpan now)
    {
        if (_isDetecting && now >= _nextRetryTime)
        {
            foreach (var port in _provider.GetPortNames())
            {
                _connection = _provider.TryOpen(port);
                if (_connection != null)
                {
                    _connectedPort = port;
                    _state = ConnectionState.Connected;
                    _lastDataReceivedTime = now;
                    _isDetecting = false;
                    return;
                }
            }
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now.Add(_backoffTime);
            _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
            _isDetecting = false;
        }
    }

    private void ContinueConnection(TimeSpan now)
    {
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _lastDataReceivedTime = now;
            }

            if (now - _lastDataReceivedTime >= _options.SilenceTimeout)
            {
                _connection.Dispose();
                _connection = null;
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now.Add(_backoffTime);
                _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
            }
        }
        catch (IOException)
        {
            _connection.Dispose();
            _connection = null;
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now.Add(_backoffTime);
            _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
        }
    }

    private void ContinueRetry(TimeSpan now)
    {
        if (now >= _nextRetryTime)
        {
            StartDetection(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
