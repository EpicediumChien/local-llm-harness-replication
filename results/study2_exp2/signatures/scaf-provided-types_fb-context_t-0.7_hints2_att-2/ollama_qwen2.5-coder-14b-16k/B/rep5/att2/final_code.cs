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
    private TimeSpan _backoff;
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _nextRetryTime = TimeSpan.Zero;
        _backoff = _options.InitialBackoff;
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
                DetectPort(now);
                break;
            case ConnectionState.Detecting:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoff;
                    _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                }
                break;
            case ConnectionState.Connected:
                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoff;
                    _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                    Disconnect();
                }
                else
                {
                    try
                    {
                        byte[] data = _currentConnection.ReadAvailable();
                        _packetAssembler.Feed(data);
                        _lastPacketTime = now;
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextRetryTime = now + _backoff;
                        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                        Disconnect();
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

        if (_state == ConnectionState.Connected)
        {
            _isWarningVisible = false;
        }
        else
        {
            _isWarningVisible = true;
        }
    }

    private void DetectPort(TimeSpan now)
    {
        _lastPacketTime = now;
        foreach (string portName in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(portName);
            if (_currentConnection != null)
            {
                _packetAssembler.PacketReceived += OnPacketReceived;
                _state = ConnectionState.Connected;
                _connectedPort = portName;
                _backoff = _options.InitialBackoff;
                return;
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }

    private void Disconnect()
    {
        _packetAssembler.PacketReceived -= OnPacketReceived;
        _currentConnection?.Dispose();
        _currentConnection = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        Disconnect();
    }
}
