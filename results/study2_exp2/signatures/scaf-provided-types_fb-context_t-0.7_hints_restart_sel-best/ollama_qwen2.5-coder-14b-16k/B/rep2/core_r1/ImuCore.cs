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
    private TimeSpan _silenceStart;
    private TimeSpan _backoff = TimeSpan.FromSeconds(1);
    private PacketAssembler _packetAssembler = new PacketAssembler();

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
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                DetectPort(now);
                break;
            case ConnectionState.Detecting:
                if (_state == ConnectionState.Detecting && now >= _silenceStart + _options.DetectWindow)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                }
                break;
            case ConnectionState.Connected:
                try
                {
                    byte[] data = _currentConnection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    if (data.Length > 0) _silenceStart = now;
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _currentConnection.Dispose();
                    _currentConnection = null;
                }
                if (now >= _silenceStart + _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _currentConnection.Dispose();
                    _currentConnection = null;
                }
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _silenceStart + _backoff)
                {
                    _state = ConnectionState.Detecting;
                    _isWarningVisible = false;
                    _backoff = TimeSpan.Min(_backoff * 2, _options.MaxBackoff);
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
        foreach (string portName in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(portName);
            if (_currentConnection == null) continue;

            _connectedPort = portName;
            _silenceStart = now;
            _state = ConnectionState.Connected;
            _isWarningVisible = false;
            _packetAssembler.PacketReceived += OnPacketReceived;
            return;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
