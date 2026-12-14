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
    private TimeSpan _nextTickTime;
    private TimeSpan _backoffTime;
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
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _nextTickTime = now + _options.DetectWindow;
            _backoffTime = _options.InitialBackoff;
        }

        if (_state == ConnectionState.Detecting)
        {
            if (now >= _nextTickTime)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
            }
            else
            {
                TryConnect(now);
            }
        }

        if (_state == ConnectionState.Connected)
        {
            try
            {
                byte[] data = _currentConnection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (data.Length > 0) _isWarningVisible = false;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
            }
        }

        if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextTickTime)
            {
                _state = ConnectionState.Detecting;
                _nextTickTime = now + _options.DetectWindow;
                _backoffTime = TimeSpan.FromTicks(Math.Min(_backoffTime.Ticks * 2, _options.MaxBackoff.Ticks));
            }
        }
    }

    private void TryConnect(TimeSpan now)
    {
        foreach (string port in _provider.GetPortNames())
        {
            _currentConnection = _provider.TryOpen(port);
            if (_currentConnection != null)
            {
                _connectedPort = port;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                _packetAssembler.PacketReceived += OnPacketReceived;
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
        _currentConnection?.Dispose();
        _currentConnection = null;
    }
}
