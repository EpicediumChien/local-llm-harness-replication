using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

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
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoffTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _state = ConnectionState.NotStarted;
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _nextRetryTime = TimeSpan.Zero;
            _backoffTime = _options.InitialBackoff;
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
                _backoffTime = _options.InitialBackoff;
                DetectPort(now);
            }
            else if (_state == ConnectionState.Detecting)
            {
                if (now >= _nextRetryTime)
                {
                    _nextRetryTime = now + _backoffTime;
                    _state = ConnectionState.WaitingToRetry;
                }
            }
            else if (_state == ConnectionState.Connected)
            {
                try
                {
                    byte[] data = _currentConnection.ReadAvailable();
                    _packetAssembler.Feed(data);
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _currentConnection?.Dispose();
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
            _currentConnection = null;
        }

        private void DetectPort(TimeSpan now)
        {
            _connectedPort = null;
            foreach (string portName in _provider.GetPortNames())
            {
                ISerialConnection? connection = _provider.TryOpen(portName);
                if (connection == null) continue;

                _currentConnection = connection;
                _packetAssembler = new PacketAssembler();
                _packetAssembler.PacketReceived += OnPacketReceived;
                _nextRetryTime = now + _options.DetectWindow;

                _state = ConnectionState.Detecting;
                _isWarningVisible = true;
                return;
            }

            _state = ConnectionState.WaitingToRetry;
            _isWarningVisible = true;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        }

        private void OnPacketReceived(byte[] packet)
        {
            _isWarningVisible = false;
            _nextRetryTime = TimeSpan.Zero;
            PacketReceived?.Invoke(packet);
        }
    }
}
