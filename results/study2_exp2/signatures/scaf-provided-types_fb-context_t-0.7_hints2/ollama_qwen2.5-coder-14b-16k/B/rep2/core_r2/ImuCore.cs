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
    private ISerialConnection? _connection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _nextAttemptTime;
    private int _backoffAttempts;
    private TimeSpan _silenceTimeoutStart;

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
            _nextAttemptTime = now;
            _backoffAttempts = 0;
        }

        if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextAttemptTime)
            {
                DetectPort(now);
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            if (now >= _nextAttemptTime)
            {
                try
                {
                    byte[] data = _connection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    _silenceTimeoutStart = now;
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _nextAttemptTime = now + GetBackoffTime();
                    _backoffAttempts++;
                    _connection?.Dispose();
                    _connection = null;
                }
            }
            else if (now - _silenceTimeoutStart >= _options.SilenceTimeout)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _nextAttemptTime = now + GetBackoffTime();
                _backoffAttempts++;
                _connection?.Dispose();
                _connection = null;
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextAttemptTime)
            {
                _state = ConnectionState.Detecting;
                _nextAttemptTime = now;
                _backoffAttempts = 0;
            }
        }
    }

    private void DetectPort(TimeSpan now)
    {
        _isWarningVisible = true;
        foreach (string portName in _provider.GetPortNames().OrderBy(p => p))
        {
            ISerialConnection? connection = _provider.TryOpen(portName);
            if (connection != null)
            {
                _connection = connection;
                _connectedPort = portName;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                _nextAttemptTime = now + _options.SilenceTimeout;
                _silenceTimeoutStart = now;
                _packetAssembler.PacketReceived += OnPacketReceived;
                break;
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _silenceTimeoutStart = TimeSpan.MaxValue; // Reset silence timeout
    }

    private TimeSpan GetBackoffTime()
    {
        TimeSpan backoff = TimeSpan.FromTicks(_options.InitialBackoff.Ticks * (1 << _backoffAttempts));
        return backoff > _options.MaxBackoff ? _options.MaxBackoff : backoff;
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _packetAssembler.PacketReceived -= OnPacketReceived;
    }
}
