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
    private PacketAssembler _packetAssembler = new();
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;
    private TimeSpan _lastActivityTime;
    private TimeSpan _detectStartTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _nextRetryTime = TimeSpan.Zero;
        _backoffTime = _options.InitialBackoff;
        _lastActivityTime = TimeSpan.Zero;

        _packetAssembler.PacketReceived += packet => PacketReceived?.Invoke(packet);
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
                    _detectStartTime = now;
                    DetectPort(now);
                }
                break;

            case ConnectionState.Connected:
                if (now >= _lastActivityTime + _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoffTime;
                    _isWarningVisible = true;
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                }
                else
                {
                    try
                    {
                        byte[] data = _currentConnection.ReadAvailable();
                        _packetAssembler.Feed(data);
                        _lastActivityTime = now;
                        _isWarningVisible = false;
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextRetryTime = now + _backoffTime;
                        _isWarningVisible = true;
                        _currentConnection?.Dispose();
                        _currentConnection = null;
                    }
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    _backoffTime = _backoffTime < _options.MaxBackoff ? _backoffTime * 2 : _options.MaxBackoff;
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
    }

    private void DetectPort(TimeSpan now)
    {
        _isWarningVisible = true;
        foreach (string portName in _provider.GetPortNames())
        {
            if (_currentConnection != null)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
            }

            _currentConnection = _provider.TryOpen(portName);
            if (_currentConnection == null) continue;

            _connectedPort = portName;
            _state = ConnectionState.Connected;
            _lastActivityTime = now;
            _isWarningVisible = false;

            _backoffTime = _options.InitialBackoff;
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoffTime;
    }
}
