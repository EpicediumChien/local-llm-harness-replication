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
    private TimeSpan _detectStartTime;
    private TimeSpan _backoffTime;
    private TimeSpan _lastPacketTime;
    private int _currentPortIndex;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler.PacketReceived += OnPacketReceived;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                _detectStartTime = now;
                _backoffTime = _options.InitialBackoff;
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                if (now - _detectStartTime >= _options.DetectWindow)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                }
                break;

            case ConnectionState.Connected:
                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _connection?.Dispose();
                    _connection = null;
                }
                else
                {
                    try
                    {
                        byte[] data = _connection.ReadAvailable();
                        _packetAssembler.Feed(data);
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _isWarningVisible = true;
                        _connection?.Dispose();
                        _connection = null;
                    }
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now - _detectStartTime >= _backoffTime)
                {
                    _state = ConnectionState.Detecting;
                    _isWarningVisible = false;
                    _detectStartTime = now;
                    StartDetection(now);
                    _backoffTime = TimeSpan.FromTicks(Math.Min(_backoffTime.Ticks * 2, _options.MaxBackoff.Ticks));
                }
                break;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }

    private void StartDetection(TimeSpan now)
    {
        _currentPortIndex = 0;
        foreach (string portName in _provider.GetPortNames().OrderBy(p => p))
        {
            _connection = _provider.TryOpen(portName);
            if (_connection != null)
            {
                _connectedPort = portName;
                _lastPacketTime = now;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                return;
            }
        }
        _state = ConnectionState.WaitingToRetry;
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = TimeSpan.FromTicks(DateTime.Now.Ticks);
        _isWarningVisible = false;
        PacketReceived?.Invoke(packet);
    }
}
