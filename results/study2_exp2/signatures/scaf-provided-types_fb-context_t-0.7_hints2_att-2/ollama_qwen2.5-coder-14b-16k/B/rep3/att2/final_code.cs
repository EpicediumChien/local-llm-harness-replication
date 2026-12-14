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
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextRetryTime;
    private ISerialConnection? _currentConnection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _currentBackoff;
    private TimeSpan _maxBackoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _maxBackoff = _options.MaxBackoff;
        _currentBackoff = _options.InitialBackoff;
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
                DetectConnection(now);
                break;
            case ConnectionState.Detecting:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _currentBackoff;
                    _currentBackoff = _currentBackoff > _maxBackoff ? _maxBackoff : _currentBackoff * 2;
                }
                break;
            case ConnectionState.Connected:
                if (now >= _lastPacketTime + _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _currentBackoff;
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
                        if (data.Length > 0) _lastPacketTime = now;
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextRetryTime = now + _currentBackoff;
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
                    _isWarningVisible = true;
                    _currentBackoff = _options.InitialBackoff;
                    DetectConnection(now);
                }
                break;
        }
    }

    private void DetectConnection(TimeSpan now)
    {
        _isWarningVisible = true;
        _currentConnection?.Dispose();
        _currentConnection = null;

        foreach (string portName in _provider.GetPortNames())
        {
            ISerialConnection? connection = _provider.TryOpen(portName);
            if (connection == null) continue;

            _currentConnection = connection;
            _connectedPort = portName;
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            _isWarningVisible = false;
            return;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
    }
}
