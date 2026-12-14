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
        private ISerialConnection? _connection;
        private TimeSpan _nextTick;
        private TimeSpan _backoff;
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketReceivedTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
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
                _nextTick = now;
                _backoff = _options.InitialBackoff;
            }

            if (now < _nextTick) return;

            switch (_state)
            {
                case ConnectionState.Detecting:
                    DetectConnection(now);
                    break;
                case ConnectionState.Connected:
                    MaintainConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    RetryConnection(now);
                    break;
            }
        }

        private void DetectConnection(TimeSpan now)
        {
            foreach (var portName in _provider.GetPortNames())
            {
                _connection = _provider.TryOpen(portName);
                if (_connection != null)
                {
                    _connectedPort = portName;
                    _state = ConnectionState.Connected;
                    _isWarningVisible = false;
                    _lastPacketReceivedTime = now;
                    _nextTick = now + _options.SilenceTimeout;
                    break;
                }
            }

            if (_state == ConnectionState.Detecting)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextTick = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
            }
        }

        private void MaintainConnection(TimeSpan now)
        {
            try
            {
                byte[] data = _connection!.ReadAvailable();
                _packetAssembler.Feed(data);

                if (data.Length > 0)
                {
                    _lastPacketReceivedTime = now;
                }
                else
                {
                    if (now - _lastPacketReceivedTime >= _options.SilenceTimeout)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _nextTick = now + _backoff;
                        _isWarningVisible = true;
                        _connection.Dispose();
                        _connection = null;
                    }
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextTick = now + _backoff;
                _isWarningVisible = true;
                _connection?.Dispose();
                _connection = null;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _nextTick = now;
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _packetAssembler.PacketReceived -= OnPacketReceived;
        }
    }
}
