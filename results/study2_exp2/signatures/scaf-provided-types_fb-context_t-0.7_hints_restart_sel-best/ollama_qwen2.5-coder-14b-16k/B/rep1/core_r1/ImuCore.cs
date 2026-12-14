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
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private int _retryAttempts;
        private PacketAssembler _packetAssembler;
        private bool _isWarningVisible;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
        }

        private ConnectionState _state;
        public ConnectionState State
        {
            get => _state;
            private set
            {
                if (_state != value)
                {
                    _state = value;
                    _isWarningVisible = _state != ConnectionState.Connected;
                }
            }
        }

        public string? ConnectedPort { get; private set; }
        public bool IsWarningVisible => _isWarningVisible;

        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            switch (State)
            {
                case ConnectionState.NotStarted:
                    State = ConnectionState.Detecting;
                    _nextRetryTime = now;
                    break;

                case ConnectionState.Detecting:
                    DetectPort(now);
                    break;

                case ConnectionState.Connected:
                    ReadFromConnection(now);
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetryTime)
                    {
                        State = ConnectionState.Detecting;
                        _retryAttempts = Math.Min(_retryAttempts * 2, (int)_options.MaxBackoff.TotalMilliseconds);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _connection = null;
        }

        private void DetectPort(TimeSpan now)
        {
            foreach (var portName in _provider.GetPortNames())
            {
                _connection = _provider.TryOpen(portName);
                if (_connection == null) continue;

                ConnectedPort = portName;
                State = ConnectionState.Connected;
                _lastPacketTime = now;
                _retryAttempts = (int)_options.InitialBackoff.TotalMilliseconds;
                return;
            }

            State = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + TimeSpan.FromMilliseconds(_retryAttempts);
        }

        private void ReadFromConnection(TimeSpan now)
        {
            try
            {
                byte[] data = _connection.ReadAvailable();
                _packetAssembler.Feed(data);

                if (data.Length > 0)
                {
                    _lastPacketTime = now;
                }
                else if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    State = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + TimeSpan.FromMilliseconds(_retryAttempts);
                }
            }
            catch (IOException)
            {
                State = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + TimeSpan.FromMilliseconds(_retryAttempts);
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
