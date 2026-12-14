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
    private ISerialConnection? _serialConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;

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
    public bool IsWarningVisible => _state == ConnectionState.WaitingToRetry;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _nextRetryTime = now + _options.DetectWindow;
            _DetectPort(now);
        }
        else if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _serialConnection?.Dispose();
                _serialConnection = null;
            }
            else
            {
                try
                {
                    byte[] data = _serialConnection.ReadAvailable();
                    _packetAssembler.Feed(data);
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    _serialConnection?.Dispose();
                    _serialConnection = null;
                }
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _backoffTime = _options.InitialBackoff;
                _DetectPort(now);
            }
        }
    }

    public void Dispose()
    {
        _serialConnection?.Dispose();
        _serialConnection = null;
    }

    private void _DetectPort(TimeSpan now)
    {
        foreach (string portName in _provider.GetPortNames())
        {
            _serialConnection = _provider.TryOpen(portName);
            if (_serialConnection != null)
            {
                _connectedPort = portName;
                _lastPacketTime = now;
                _state = ConnectionState.Connected;
                return;
            }
        }
        _state = ConnectionState.WaitingToRetry;
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = TimeSpan.MaxValue; // Reset to max value to ensure we don't go into silence timeout immediately
        PacketReceived?.Invoke(packet);
    }
}
