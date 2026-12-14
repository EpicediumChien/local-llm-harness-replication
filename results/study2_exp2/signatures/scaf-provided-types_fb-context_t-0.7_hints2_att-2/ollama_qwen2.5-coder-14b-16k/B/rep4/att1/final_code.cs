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
        private ConnectionState _state = ConnectionState.NotStarted;
        private string? _connectedPort;
        private bool _isWarningVisible = true;
        private ISerialConnection? _currentConnection;
        private PacketAssembler _packetAssembler = new PacketAssembler();
        private TimeSpan _nextTickTime;
        private TimeSpan _backoffTime;
        private TimeSpan _lastActivityTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _nextTickTime = TimeSpan.Zero;
            _backoffTime = _options.InitialBackoff;
            _packetAssembler.PacketReceived += OnPacketReceived;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _isWarningVisible;
        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            if (now < _nextTickTime) return;

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    _nextTickTime = now + _options.DetectWindow;
                    _TryDetectPort(now);
                    break;

                case ConnectionState.Detecting:
                    if (_currentConnection != null)
                    {
                        _state = ConnectionState.Connected;
                        _isWarningVisible = false;
                        _connectedPort = _provider.GetPortNames().FirstOrDefault();
                        _lastActivityTime = now;
                    }
                    else
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextTickTime = now + _backoffTime;
                        _backoffTime = _backoffTime > _options.MaxBackoff ? _options.MaxBackoff : _backoffTime * 2;
                        _isWarningVisible = true;
                    }
                    break;

                case ConnectionState.Connected:
                    if (_currentConnection == null)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextTickTime = now + _backoffTime;
                        _backoffTime = _backoffTime > _options.MaxBackoff ? _options.MaxBackoff : _backoffTime * 2;
                        _isWarningVisible = true;
                    }
                    else
                    {
                        try
                        {
                            byte[] data = _currentConnection.ReadAvailable();
                            _packetAssembler.Feed(data);
                            if (data.Length > 0) _lastActivityTime = now;
                            if (now - _lastActivityTime > _options.SilenceTimeout)
                            {
                                _state = ConnectionState.WaitingToRetry;
                                _nextTickTime = now + _backoffTime;
                                _backoffTime = _backoffTime > _options.MaxBackoff ? _options.MaxBackoff : _backoffTime * 2;
                                _isWarningVisible = true;
                                _currentConnection.Dispose();
                                _currentConnection = null;
                            }
                        }
                        catch (IOException)
                        {
                            _state = ConnectionState.WaitingToRetry;
                            _nextTickTime = now + _backoffTime;
                            _backoffTime = _backoffTime > _options.MaxBackoff ? _options.MaxBackoff : _backoffTime * 2;
                            _isWarningVisible = true;
                            _currentConnection.Dispose();
                            _currentConnection = null;
                        }
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    _state = ConnectionState.Detecting;
                    _nextTickTime = now + _options.DetectWindow;
                    _backoffTime = _options.InitialBackoff;
                    _TryDetectPort(now);
                    break;
            }
        }

        public void Dispose()
        {
            _currentConnection?.Dispose();
            _currentConnection = null;
        }

        private void _TryDetectPort(TimeSpan now)
        {
            foreach (string portName in _provider.GetPortNames())
            {
                ISerialConnection? connection = _provider.TryOpen(portName);
                if (connection != null)
                {
                    _currentConnection = connection;
                    _nextTickTime = now + _options.DetectWindow;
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
