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
        private TimeSpan _nextDetectionTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoff = TimeSpan.FromSeconds(1);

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
                    _nextDetectionTime = now + _options.DetectWindow;
                    DetectPort(now);
                    break;

                case ConnectionState.Detecting:
                    if (now >= _nextDetectionTime)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextRetryTime = now + _options.InitialBackoff;
                    }
                    break;

                case ConnectionState.Connected:
                    if (now >= _nextRetryTime)
                    {
                        _state = ConnectionState.Detecting;
                        _nextDetectionTime = now + _options.DetectWindow;
                        DetectPort(now);
                    }
                    else
                    {
                        TryReadData(now);
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetryTime)
                    {
                        _state = ConnectionState.Detecting;
                        _nextDetectionTime = now + _options.DetectWindow;
                        DetectPort(now);
                        _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;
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
            _isWarningVisible = true;
            _connectedPort = null;
            _backoff = _options.InitialBackoff;
            _currentConnection?.Dispose();
            _currentConnection = null;

            foreach (string portName in _provider.GetPortNames())
            {
                _currentConnection = _provider.TryOpen(portName);
                if (_currentConnection == null) continue;

                _connectedPort = portName;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                _nextRetryTime = now + _options.SilenceTimeout;
                break;
            }
        }

        private void TryReadData(TimeSpan now)
        {
            try
            {
                byte[] data = _currentConnection.ReadAvailable();
                _packetAssembler.Feed(data);
                _nextRetryTime = now + _options.SilenceTimeout;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                _isWarningVisible = true;
                _currentConnection?.Dispose();
                _currentConnection = null;
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
