using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core
{
    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private ISerialConnection? _connection;
        private PacketAssembler _assembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _lastAttemptTime;
        private TimeSpan _backoffTime;
        private ConnectionState _state;
        private string? _connectedPort;
        private bool _isWarningVisible;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _assembler = new PacketAssembler();
            _state = ConnectionState.NotStarted;
            _isWarningVisible = true;
            _assembler.PacketReceived += OnPacketReceived;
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
                    _lastAttemptTime = now;
                    _backoffTime = _options.InitialBackoff;
                    _TryConnect(now);
                    break;
                case ConnectionState.Detecting:
                    if (now - _lastAttemptTime >= _options.DetectWindow)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _isWarningVisible = true;
                    }
                    else
                    {
                        _TryConnect(now);
                    }
                    break;
                case ConnectionState.Connected:
                    try
                    {
                        byte[] data = _connection.ReadAvailable();
                        if (data.Length > 0)
                        {
                            _assembler.Feed(data);
                            _lastPacketTime = now;
                            _isWarningVisible = false;
                        }
                        else if (now - _lastPacketTime >= _options.SilenceTimeout)
                        {
                            _state = ConnectionState.WaitingToRetry;
                            _isWarningVisible = true;
                            _connection.Dispose();
                            _connection = null;
                        }
                    }
                    catch (IOException)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _isWarningVisible = true;
                        _connection.Dispose();
                        _connection = null;
                    }
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now - _lastAttemptTime >= _backoffTime)
                    {
                        _state = ConnectionState.Detecting;
                        _lastAttemptTime = now;
                        _backoffTime = _backoffTime > _options.MaxBackoff ? _options.MaxBackoff : _backoffTime * 2;
                        _TryConnect(now);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _connection = null;
        }

        private void _TryConnect(TimeSpan now)
        {
            foreach (string portName in _provider.GetPortNames().OrderBy(port => port))
            {
                ISerialConnection? connection = _provider.TryOpen(portName);
                if (connection != null)
                {
                    _connection = connection;
                    _connectedPort = portName;
                    _lastPacketTime = now;
                    _state = ConnectionState.Connected;
                    _isWarningVisible = false;
                    break;
                }
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
