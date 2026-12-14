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
    private PacketAssembler _packetAssembler = new();
    private TimeSpan _lastPacketReceived;
    private TimeSpan _lastTick;
    private TimeSpan _backoff;
    private string? _connectedPort;
    private ConnectionState _state;
    private bool _isWarningVisible;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
        _isWarningVisible = true;

        _packetAssembler.PacketReceived += OnPacketReceived;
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
            _lastTick = now;
            DetectPort(now);
            return;
        }

        if (_state == ConnectionState.Detecting)
        {
            if (now - _lastTick >= _options.DetectWindow)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _backoff = _options.InitialBackoff;
            }
            else
            {
                DetectPort(now);
            }
            return;
        }

        if (_state == ConnectionState.Connected)
        {
            try
            {
                byte[] data = _connection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (data.Length > 0)
                {
                    _lastPacketReceived = now;
                    _isWarningVisible = false;
                }
                else if (now - _lastPacketReceived >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _backoff = _options.InitialBackoff;
                    _connection.Dispose();
                    _connection = null;
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _backoff = _options.InitialBackoff;
                _connection.Dispose();
                _connection = null;
            }
            return;
        }

        if (_state == ConnectionState.WaitingToRetry)
        {
            if (now - _lastTick >= _backoff)
            {
                _state = ConnectionState.Detecting;
                _lastTick = now;
                DetectPort(now);
                _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
            }
            return;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (string port in _provider.GetPortNames())
        {
            ISerialConnection? connection = _provider.TryOpen(port);
            if (connection != null)
            {
                try
                {
                    byte[] data = connection.ReadAvailable();
                    if (data.Length > 0 && PacketValidator.IsValidChecksum(data))
                    {
                        _connection = connection;
                        _connectedPort = port;
                        _state = ConnectionState.Connected;
                        _lastPacketReceived = now;
                        _isWarningVisible = false;
                        _packetAssembler.Feed(data);
                        return;
                    }
                }
                catch (IOException)
                {
                    connection.Dispose();
                }
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
