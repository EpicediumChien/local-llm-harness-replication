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
    private TimeSpan _nextRetryTime;
    private int _retryAttempts;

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
                DetectConnection(now);
                break;

            case ConnectionState.Connected:
                CheckConnection(now);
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
        _currentConnection = null;
    }

    private void DetectConnection(TimeSpan now)
    {
        foreach (var port in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(port);
            if (connection == null) continue;

            _currentConnection = connection;
            _connectedPort = port;
            _lastPacketTime = now;
            _state = ConnectionState.Connected;
            _isWarningVisible = false;
            _retryAttempts = 0;
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _options.InitialBackoff;
        _retryAttempts = 1;
        _isWarningVisible = true;
    }

    private void CheckConnection(TimeSpan now)
    {
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _options.InitialBackoff;
            _retryAttempts = 1;
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
            return;
        }

        try
        {
            var data = _currentConnection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (data.Length > 0)
            {
                _lastPacketTime = now;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _options.InitialBackoff;
            _retryAttempts = 1;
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
