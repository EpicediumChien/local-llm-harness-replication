using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Imu.Core; // Add this line to include the namespace

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private ISerialConnection? _serialConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastPacketReceivedTime;
    private TimeSpan _nextAttemptTime;
    private TimeSpan _backoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _backoff = _options.InitialBackoff;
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
                _nextAttemptTime = now;
                break;

            case ConnectionState.Detecting:
                if (now >= _nextAttemptTime)
                {
                    _nextAttemptTime = now + _options.DetectWindow;
                    foreach (var portName in _provider.GetPortNames())
                    {
                        _serialConnection = _provider.TryOpen(portName);
                        if (_serialConnection != null)
                        {
                            _connectedPort = portName;
                            _state = ConnectionState.Connected;
                            _lastPacketReceivedTime = now;
                            return;
                        }
                    }
                    _state = ConnectionState.WaitingToRetry;
                }
                break;

            case ConnectionState.Connected:
                if (now >= _nextAttemptTime)
                {
                    _state = ConnectionState.WaitingToRetry;
                }
                else
                {
                    try
                    {
                        var data = _serialConnection.ReadAvailable();
                        _packetAssembler.Feed(data);
                        if (data.Length > 0)
                        {
                            _lastPacketReceivedTime = now;
                            _isWarningVisible = false;
                        }
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                    }
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttemptTime)
                {
                    _state = ConnectionState.Detecting;
                    _nextAttemptTime = now + _backoff;
                    _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                    _isWarningVisible = true;
                }
                break;
        }
    }

    public void Dispose()
    {
        _serialConnection?.Dispose();
        _serialConnection = null;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketReceivedTime = TimeSpan.MaxValue; // Reset silence timeout
    }
}
