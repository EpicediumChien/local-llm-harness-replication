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
    private TimeSpan _lastActivityTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;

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
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                _nextRetryTime = now;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextRetryTime)
                {
                    DetectPort(now);
                }
                break;

            case ConnectionState.Connected:
                if (now >= _lastActivityTime + _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _options.InitialBackoff;
                    _backoffTime = _options.InitialBackoff;
                    _isWarningVisible = true;
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                }
                else
                {
                    ReadFromConnection(now);
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    _nextRetryTime = now;
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (var port in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(port);
            if (_currentConnection != null)
            {
                _connectedPort = port;
                _lastActivityTime = now;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                break;
            }
        }
    }

    private void ReadFromConnection(TimeSpan now)
    {
        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _lastActivityTime = now;
                _isWarningVisible = false;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoffTime;
            _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
            _isWarningVisible = true;
            _currentConnection.Dispose();
            _currentConnection = null;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
