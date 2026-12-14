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
        private ConnectionState _state;
        private string? _connectedPort;
        private bool _isWarningVisible;
        private ISerialConnection? _currentConnection;
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private int _retryAttempts;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _state = ConnectionState.NotStarted;
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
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
                    DetectPort(now);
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
            _currentConnection?.Dispose();
            _currentConnection = null;
        }

        private void DetectPort(TimeSpan now)
        {
            foreach (var portName in _provider.GetPortNames())
            {
                var connection = _provider.TryOpen(portName);
                if (connection == null) continue;

                _currentConnection = connection;
                _connectedPort = portName;
                _state = ConnectionState.Connected;
                _lastPacketTime = now;
                _retryAttempts = 0;
                _isWarningVisible = false;
                return;
            }

            if (_state == ConnectionState.Detecting)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
            }
        }

        private void MaintainConnection(TimeSpan now)
        {
            try
            {
                var data = _currentConnection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (data.Length > 0) _lastPacketTime = now;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
                _retryAttempts = 0;
                _isWarningVisible = true;
            }

            if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _options.InitialBackoff;
                _retryAttempts = 0;
                _isWarningVisible = true;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            if (now >= _nextRetryTime)
            {
                _state = ConnectionState.Detecting;
                _retryAttempts++;
                if (_retryAttempts >= 10) _retryAttempts = 9;
                _nextRetryTime = now + _options.InitialBackoff * (int)Math.Pow(2, _retryAttempts);
                _currentConnection?.Dispose();
                _currentConnection = null;
                _connectedPort = null;
                _isWarningVisible = true;
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
            _lastPacketTime = TimeSpan.MaxValue; // Ensure no timeout while packets are received
            _isWarningVisible = false;
        }
    }
}
