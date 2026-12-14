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
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextDetectionTime;
    private TimeSpan _backoffTime;
    private TimeSpan _now;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        _now = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                _nextDetectionTime = now + _options.DetectWindow;
                _backoffTime = _options.InitialBackoff;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextDetectionTime)
                {
                    TryConnectToFirstAvailablePort();
                }
                break;

            case ConnectionState.Connected:
                if (now - _lastPacketTime > _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextDetectionTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    _isWarningVisible = true;
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                }
                else
                {
                    ReadFromCurrentConnection();
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextDetectionTime)
                {
                    _state = ConnectionState.Detecting;
                    _nextDetectionTime = now + _options.DetectWindow;
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
    }

    private void TryConnectToFirstAvailablePort()
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection != null)
            {
                _currentConnection = connection;
                _connectedPort = portName;
                _isWarningVisible = false;
                _state = ConnectionState.Connected;
                _lastPacketTime = _now;
                _packetAssembler.PacketReceived += OnPacketReceived;
                return;
            }
        }

        _state = ConnectionState.WaitingToRetry;
        _nextDetectionTime = _now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
    }

    private void ReadFromCurrentConnection()
    {
        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (data.Length > 0)
            {
                _lastPacketTime = _now;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextDetectionTime = _now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
