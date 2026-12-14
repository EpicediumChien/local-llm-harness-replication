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
    private TimeSpan _lastPacketReceived;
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
                _backoffTime = _options.InitialBackoff;
                _nextRetryTime = now + _backoffTime;
                DetectPort(now);
                break;
            case ConnectionState.Detecting:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                }
                break;
            case ConnectionState.Connected:
                if (now - _lastPacketReceived >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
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
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextRetryTime = now + _backoffTime;
                        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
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
                    DetectPort(now);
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
        foreach (string portName in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(portName);
            if (_currentConnection != null)
            {
                _connectedPort = portName;
                _isWarningVisible = false;
                _state = ConnectionState.Connected;
                _lastPacketReceived = now;
                return;
            }
        }
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketReceived = TimeSpan.MaxValue; // Reset silence timeout
        PacketReceived?.Invoke(packet);
    }
}
