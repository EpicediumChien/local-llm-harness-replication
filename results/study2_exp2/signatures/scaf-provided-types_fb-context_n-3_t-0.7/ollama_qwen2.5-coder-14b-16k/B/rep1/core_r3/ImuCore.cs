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
        private PacketAssembler _packetAssembler;
        private ConnectionState _state;
        private string? _connectedPort;
        private bool _isWarningVisible;
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoffTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
            _isWarningVisible = true;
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
                    _nextRetryTime = now;
                    break;
                case ConnectionState.Detecting:
                    DetectPort(now);
                    break;
                case ConnectionState.Connected:
                    MaintainConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    RetryConnection(now);
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
        }

        private void DetectPort(TimeSpan now)
        {
            foreach (var portName in _provider.GetPortNames())
            {
                var connection = _provider.TryOpen(portName);
                if (connection == null) continue;

                _connection = connection;
                _connectedPort = portName;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
                _lastPacketTime = now;
                _packetAssembler.Feed(Array.Empty<byte>());
                break;
            }

            if (_state == ConnectionState.Detecting)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
                _backoffTime = _options.InitialBackoff;
            }
        }

        private void MaintainConnection(TimeSpan now)
        {
            try
            {
                var data = _connection!.ReadAvailable();
                _packetAssembler.Feed(data);
                _lastPacketTime = now;
                _isWarningVisible = false;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
                _backoffTime = _options.InitialBackoff;
                _connection.Dispose();
                _connection = null;
                _connectedPort = null;
                _isWarningVisible = true;
            }

            if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
                _backoffTime = _options.InitialBackoff;
                _connection.Dispose();
                _connection = null;
                _connectedPort = null;
                _isWarningVisible = true;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _isWarningVisible = true;
                _connection?.Dispose();
                _connection = null;
                _connectedPort = null;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _nextRetryTime = now + _backoffTime;
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
