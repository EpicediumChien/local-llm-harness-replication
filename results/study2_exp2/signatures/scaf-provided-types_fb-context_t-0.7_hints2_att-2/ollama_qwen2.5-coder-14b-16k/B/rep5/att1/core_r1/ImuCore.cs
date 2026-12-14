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
    private TimeSpan _nextTick;
    private TimeSpan _backoff = TimeSpan.FromSeconds(1);
    private TimeSpan _lastActivity;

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
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _nextTick = now;
            _backoff = _options.InitialBackoff;
        }

        if (now < _nextTick) return;

        switch (_state)
        {
            case ConnectionState.Detecting:
                DetectPort(now);
                break;
            case ConnectionState.Connected:
                MaintainConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                RetryConnection(now);
                break;
        }
    }

    private void DetectPort(TimeSpan now)
    {
        _isWarningVisible = true;
        foreach (var port in _provider.GetPortNames())
        {
            if (_currentConnection != null)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
            }

            _currentConnection = _provider.TryOpen(port);
            if (_currentConnection == null) continue;

            _connectedPort = port;
            _state = ConnectionState.Connected;
            _lastActivity = now;
            _packetAssembler.PacketReceived += OnPacketReceived;
            _isWarningVisible = false;
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextTick = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void MaintainConnection(TimeSpan now)
    {
        if (now - _lastActivity >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTick = now + _backoff;
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
            return;
        }

        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _lastActivity = now;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTick = now + _backoff;
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        if (now >= _nextTick)
        {
            _state = ConnectionState.Detecting;
            _nextTick = now;
            _backoff = _options.InitialBackoff;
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
        _packetAssembler.PacketReceived -= OnPacketReceived;
    }
}
