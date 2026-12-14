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
    private string? _connectedPort = null;
    private bool _isWarningVisible = true;
    private ISerialConnection? _currentConnection = null;
    private PacketAssembler _packetAssembler = new();
    private TimeSpan _nextDetectionTime = TimeSpan.Zero;
    private TimeSpan _backoffTime = TimeSpan.Zero;
    private TimeSpan _lastPacketTime = TimeSpan.Zero;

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
                _nextDetectionTime = now;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextDetectionTime)
                {
                    TryDetectPort(now);
                }
                break;

            case ConnectionState.Connected:
                try
                {
                    byte[] data = _currentConnection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    _lastPacketTime = now;
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextDetectionTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    _isWarningVisible = true;
                }

                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextDetectionTime = now + _backoffTime;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    _isWarningVisible = true;
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextDetectionTime)
                {
                    _state = ConnectionState.Detecting;
                    _backoffTime = _options.InitialBackoff;
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
    }

    private void TryDetectPort(TimeSpan now)
    {
        foreach (string portName in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(portName);
            if (_currentConnection == null) continue;

            _connectedPort = portName;
            _nextDetectionTime = now + _options.DetectWindow;
            _lastPacketTime = now;
            _state = ConnectionState.Connected;
            _isWarningVisible = false;
            return;
        }

        _state = ConnectionState.WaitingToRetry;
        _nextDetectionTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketTime = TimeSpan.MaxValue; // Reset silence timeout
    }
}
