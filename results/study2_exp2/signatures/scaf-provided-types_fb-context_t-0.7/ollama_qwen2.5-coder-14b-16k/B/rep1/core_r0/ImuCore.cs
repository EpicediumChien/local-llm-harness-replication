using System;
using System.Collections.Generic;
using System.Linq;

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
        private PacketAssembler _packetAssembler = new();
        private TimeSpan _lastActivityTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoff;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _backoff = _options.InitialBackoff;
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
                    StartDetection(now);
                    break;
                case ConnectionState.Detecting:
                    PerformDetection(now);
                    break;
                case ConnectionState.Connected:
                    MaintainConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    HandleRetry(now);
                    break;
            }
        }

        public void Dispose()
        {
            _currentConnection?.Dispose();
        }

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _lastActivityTime = now;
            _nextRetryTime = now + _options.DetectWindow;
            _isWarningVisible = true;
            _connectedPort = null;
            _backoff = _options.InitialBackoff;
        }

        private void PerformDetection(TimeSpan now)
        {
            if (now > _nextRetryTime)
            {
                _state = ConnectionState.WaitingToRetry;
                return;
            }

            foreach (var port in _provider.GetPortNames())
            {
                var connection = _provider.TryOpen(port);
                if (connection == null) continue;

                _currentConnection = connection;
                _connectedPort = port;
                _state = ConnectionState.Connected;
                _lastActivityTime = now;
                _isWarningVisible = false;
                _packetAssembler.Feed(connection.ReadAvailable());
                return;
            }
        }

        private void MaintainConnection(TimeSpan now)
        {
            try
            {
                var data = _currentConnection!.ReadAvailable();
                if (data.Length > 0)
                {
                    _packetAssembler.Feed(data);
                    _lastActivityTime = now;
                }

                if (now - _lastActivityTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
            }
        }

        private void HandleRetry(TimeSpan now)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _nextRetryTime = now + _backoff;
                if (_backoff < _options.MaxBackoff)
                {
                    _backoff *= 2;
                }
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
