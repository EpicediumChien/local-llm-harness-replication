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
    private TimeSpan _nextAttemptTime;
    private TimeSpan _backoff;
    private TimeSpan _lastPacketTime;
    private ConnectionState _state;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connection?.ToString();
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                _backoff = _options.InitialBackoff;
                _nextAttemptTime = now;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextAttemptTime)
                {
                    TryDetectPort(now);
                }
                break;

            case ConnectionState.Connected:
                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextAttemptTime = now + _backoff;
                    _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                    _connection?.Dispose();
                    _connection = null;
                }
                else
                {
                    try
                    {
                        byte[] data = _connection.ReadAvailable();
                        _packetAssembler.Feed(data);
                        if (data.Length > 0)
                        {
                            _lastPacketTime = now;
                        }
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextAttemptTime = now + _backoff;
                        _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                        _connection?.Dispose();
                        _connection = null;
                    }
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttemptTime)
                {
                    _state = ConnectionState.Detecting;
                    _backoff = _options.InitialBackoff;
                }
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
    }

    private void TryDetectPort(TimeSpan now)
    {
        foreach (string portName in _provider.GetPortNames().OrderBy(p => p))
        {
            _connection = _provider.TryOpen(portName);
            if (_connection != null)
            {
                _state = ConnectionState.Connected;
                _lastPacketTime = now;
                break;
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
