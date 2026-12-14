using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private ISerialConnection? _currentConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextRetryTime;
    private int _retryAttempts;
    private List<string>? _portsToTry;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _isWarningVisible = true;
        _nextRetryTime = TimeSpan.Zero;
        _retryAttempts = 0;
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
            _isWarningVisible = true;
            DetectPort(now);
        }
        else if (_state == ConnectionState.Detecting)
        {
            if (_portsToTry != null && _portsToTry.Count > 0)
            {
                string portName = _portsToTry[0];
                _currentConnection = _provider.TryOpen(portName);
                if (_currentConnection != null)
                {
                    _state = ConnectionState.Connected;
                    _isWarningVisible = false;
                    _connectedPort = portName;
                    _portsToTry = null;
                }
                else
                {
                    _portsToTry.RemoveAt(0);
                    if (_portsToTry.Count == 0)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _isWarningVisible = true;
                        _retryAttempts++;
                        _nextRetryTime = now + _options.InitialBackoff;
                        if (_retryAttempts > 1)
                        {
                            _nextRetryTime += _options.InitialBackoff * (_retryAttempts - 1);
                            if (_nextRetryTime > now + _options.MaxBackoff)
                            {
                                _nextRetryTime = now + _options.MaxBackoff;
                            }
                        }
                    }
                }
            }
            else
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _retryAttempts++;
                _nextRetryTime = now + _options.InitialBackoff;
                if (_retryAttempts > 1)
                {
                    _nextRetryTime += _options.InitialBackoff * (_retryAttempts - 1);
                    if (_nextRetryTime > now + _options.MaxBackoff)
                    {
                        _nextRetryTime = now + _options.MaxBackoff;
                    }
                }
            }
        }
        else if (_state == ConnectionState.Connected)
        {
            if (_currentConnection == null) return;

            try
            {
                byte[] data = _currentConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _packetAssembler.Feed(data);
                    _lastPacketTime = now;
                }
                else if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _retryAttempts++;
                    _nextRetryTime = now + _options.InitialBackoff;
                    _currentConnection.Dispose();
                    _currentConnection = null;
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _retryAttempts++;
                _nextRetryTime = now + _options.InitialBackoff;
                _currentConnection.Dispose();
                _currentConnection = null;
            }
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _isWarningVisible = true;
                DetectPort(now);
            }
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _packetAssembler.PacketReceived -= OnPacketReceived;
    }

    private void DetectPort(TimeSpan now)
    {
        _connectedPort = null;
        _lastPacketTime = now;
        _nextRetryTime = now + _options.DetectWindow;
        _portsToTry = _provider.GetPortNames().ToList();
        _portsToTry.Sort();
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = TimeSpan.MaxValue;
        PacketReceived?.Invoke(packet);
    }
}
