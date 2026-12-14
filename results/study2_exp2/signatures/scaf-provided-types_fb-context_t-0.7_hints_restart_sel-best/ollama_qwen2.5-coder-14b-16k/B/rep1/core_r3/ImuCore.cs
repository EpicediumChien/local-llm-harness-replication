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
    private TimeSpan _lastPacketReceivedTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;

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
                _nextRetryTime = now + _options.InitialBackoff;
                _backoffTime = _options.InitialBackoff;
                _packetAssembler = new PacketAssembler();
                _packetAssembler.PacketReceived += OnPacketReceived;
                break;

            case ConnectionState.Detecting:
                DetectPorts(now);
                break;

            case ConnectionState.Connected:
                ProcessConnectedState(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    _nextRetryTime = now + _options.InitialBackoff;
                    _backoffTime = _options.InitialBackoff;
                }
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
    }

    private void DetectPorts(TimeSpan now)
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection == null) continue;

            _currentConnection = connection;
            _connectedPort = portName;
            _state = ConnectionState.Connected;
            _lastPacketReceivedTime = now;
            _isWarningVisible = false;
            _backoffTime = _options.InitialBackoff;

            try
            {
                var data = connection.ReadAvailable();
                _packetAssembler.Feed(data);
            }
            catch (IOException)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
                _connectedPort = null;
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _isWarningVisible = true;
            }
        }
    }

    private void ProcessConnectedState(TimeSpan now)
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            _packetAssembler.Feed(data);

            if (data.Length > 0)
            {
                _lastPacketReceivedTime = now;
                _isWarningVisible = false;
            }
            else if (now - _lastPacketReceivedTime >= _options.SilenceTimeout)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
                _connectedPort = null;
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _isWarningVisible = true;
            }
        }
        catch (IOException)
        {
            _currentConnection.Dispose();
            _currentConnection = null;
            _connectedPort = null;
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _isWarningVisible = true;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
