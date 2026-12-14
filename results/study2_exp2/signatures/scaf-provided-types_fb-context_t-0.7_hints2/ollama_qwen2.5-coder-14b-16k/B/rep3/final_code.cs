using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _nextTickTime;
    private TimeSpan _backoff;
    private TimeSpan _lastPacketTime;
    private bool _isWarningVisible;
    private ConnectionState _state;
    private string? _connectedPort;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
        _isWarningVisible = true;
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
            _nextTickTime = now.Add(_options.DetectWindow);
            _backoff = _options.InitialBackoff;
        }

        if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextTickTime)
            {
                DetectPort(now);
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            try
            {
                byte[] data = _connection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (data.Length > 0)
                {
                    _lastPacketTime = now;
                }
                else if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextTickTime = now.Add(_backoff);
                    _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                    _isWarningVisible = true;
                    _connection.Dispose();
                    _connection = null;
                    _connectedPort = null;
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextTickTime = now.Add(_backoff);
                _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                _isWarningVisible = true;
                _connection.Dispose();
                _connection = null;
                _connectedPort = null;
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextTickTime)
            {
                _state = ConnectionState.Detecting;
                _nextTickTime = now.Add(_options.DetectWindow);
                _backoff = _options.InitialBackoff;
            }
        }
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (string port in _provider.GetPortNames())
        {
            ISerialConnection? connection = _provider.TryOpen(port);
            if (connection != null)
            {
                _connection = connection;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                _lastPacketTime = now;
                _connectedPort = port;
                break;
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}
