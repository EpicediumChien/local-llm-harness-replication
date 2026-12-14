using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Imu.Core;

namespace Imu.Core
{
    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private ISerialConnection? _connection;
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoffTime;
        private ConnectionState _state;
        private string? _connectedPort;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
            _backoffTime = _options.InitialBackoff;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _state != ConnectionState.Connected;
        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    break;
                case ConnectionState.Detecting:
                    ContinueDetection(now);
                    break;
                case ConnectionState.Connected:
                    CheckConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    CheckRetry(now);
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
        }

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _lastPacketTime = now;
            _nextRetryTime = now + _options.DetectWindow;
            foreach (var port in _provider.GetPortNames())
            {
                TryConnect(port);
                if (_state == ConnectionState.Connected) break;
            }
        }

        private void ContinueDetection(TimeSpan now)
        {
            if (now >= _nextRetryTime)
            {
                foreach (var port in _provider.GetPortNames())
                {
                    TryConnect(port);
                    if (_state == ConnectionState.Connected) break;
                }
            }
        }

        private void TryConnect(string port)
        {
            _connection = _provider.TryOpen(port);
            if (_connection == null) return;

            _connectedPort = port;
            _state = ConnectionState.Connected;
            _lastPacketTime = DateTime.MinValue;
        }

        private void CheckConnection(TimeSpan now)
        {
            if (now - _lastPacketTime > _options.SilenceTimeout)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _connection?.Dispose();
                _connection = null;
                _connectedPort = null;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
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
                    _nextRetryTime = now + _backoffTime;
                    _connection?.Dispose();
                    _connection = null;
                    _connectedPort = null;
                    _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                }
            }
        }

        private void CheckRetry(TimeSpan now)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _lastPacketTime = now;
                _nextRetryTime = now + _options.DetectWindow;
                _backoffTime = _options.InitialBackoff;
                foreach (var port in _provider.GetPortNames())
                {
                    TryConnect(port);
                    if (_state == ConnectionState.Connected) break;
                }
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            _lastPacketTime = DateTime.MinValue;
            PacketReceived?.Invoke(packet);
        }
    }
}
