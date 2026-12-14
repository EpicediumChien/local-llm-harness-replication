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
    private ISerialConnection? _currentConnection;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoff;
    private bool _isWarningVisible = true;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _lastPacketReceivedTime;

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
                    _backoff = _backoff > _options.MaxBackoff ? _options.MaxBackoff : _backoff * 2;
                }
                break;
            case ConnectionState.Connected:
                if (now >= _lastPacketReceivedTime + _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                }
                else
                {
                    ReadFromPort(now);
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
        _nextRetryTime = now + _options.DetectWindow;
        foreach (var portName in _provider.GetPortNames().OrderBy(p => p))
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
            _isWarningVisible = false;
            _backoff = _options.InitialBackoff;
            _lastPacketReceivedTime = now;
            _packetAssembler.PacketReceived += OnPacketReceived;
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
    }

    private void ReadFromPort(TimeSpan now)
    {
        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _lastPacketReceivedTime = now;
                _packetAssembler.Feed(data);
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _isWarningVisible = true;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
