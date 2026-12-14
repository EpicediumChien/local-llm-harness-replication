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
    private bool _isWarningVisible;
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _nextTickTime;
    private TimeSpan _backoffTime;
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _nextTickTime = TimeSpan.Zero;
    }

    public ConnectionState State
    {
        get => _state;
        private set
        {
            _state = value;
            if (value == ConnectionState.Connected)
            {
                _isWarningVisible = false;
            }
            else
            {
                _isWarningVisible = true;
            }
        }
    }

    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _isWarningVisible;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (now < _nextTickTime) return;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                ContinueDetection(now);
                break;
            case ConnectionState.Connected:
                CheckConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                RetryConnection(now);
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _state = ConnectionState.NotStarted;
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _backoffTime = _options.InitialBackoff;
        _nextTickTime = now + _options.DetectWindow;
        _lastPacketTime = now;
        foreach (var portName in _provider.GetPortNames())
        {
            _connection = _provider.TryOpen(portName);
            if (_connection != null)
            {
                _connectedPort = portName;
                break;
            }
        }
    }

    private void ContinueDetection(TimeSpan now)
    {
        if (_connection == null) return;

        try
        {
            var data = _connection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (_lastPacketTime + _options.DetectWindow >= now)
            {
                State = ConnectionState.Connected;
                return;
            }
        }
        catch (IOException)
        {
            _connection.Dispose();
            _connection = null;
        }
    }

    private void CheckConnection(TimeSpan now)
    {
        try
        {
            var data = _connection.ReadAvailable();
            _packetAssembler.Feed(data);
            _lastPacketTime = now;
        }
        catch (IOException)
        {
            State = ConnectionState.WaitingToRetry;
            return;
        }

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            State = ConnectionState.WaitingToRetry;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        if (now < _nextTickTime) return;

        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
        _nextTickTime = now + _backoffTime;
        if (_backoffTime < _options.MaxBackoff)
        {
            _backoffTime *= 2;
        }
        StartDetection(now);
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
