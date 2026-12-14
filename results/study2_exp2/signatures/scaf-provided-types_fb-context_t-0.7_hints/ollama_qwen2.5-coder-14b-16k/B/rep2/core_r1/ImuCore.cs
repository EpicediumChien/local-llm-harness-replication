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
        private PacketAssembler _packetAssembler = new PacketAssembler();
        private TimeSpan _nextDetectionTime;
        private TimeSpan _nextRetryTime;
        private int _retryAttempts;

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
                    StartDetection(now);
                    break;
                case ConnectionState.Detecting:
                    if (now >= _nextDetectionTime)
                    {
                        TryConnect(now);
                    }
                    break;
                case ConnectionState.Connected:
                    if (now >= _nextRetryTime)
                    {
                        StartDetection(now);
                    }
                    else
                    {
                        ReadData(now);
                    }
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetryTime)
                    {
                        TryConnect(now);
                    }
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
            _nextDetectionTime = now + _options.DetectWindow;
            _retryAttempts = 0;
            _connection?.Dispose();
            _connection = null;
        }

        private void TryConnect(TimeSpan now)
        {
            foreach (var port in _provider.GetPortNames())
            {
                var connection = _provider.TryOpen(port);
                if (connection != null)
                {
                    _connection = connection;
                    _connectedPort = port;
                    _state = ConnectionState.Connected;
                    _nextRetryTime = now + _options.SilenceTimeout;
                    _isWarningVisible = false;
                    break;
                }
            }

            if (_state == ConnectionState.Connected)
            {
                return;
            }

            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + TimeSpan.FromTicks(Math.Min(_options.InitialBackoff.Ticks * (1L << _retryAttempts), _options.MaxBackoff.Ticks));
            _retryAttempts++;
            _isWarningVisible = true;
        }

        private void ReadData(TimeSpan now)
        {
            try
            {
                var data = _connection.ReadAvailable();
                _packetAssembler.Feed(data);
                _nextRetryTime = now + _options.SilenceTimeout;
            }
            catch (IOException)
            {
                StartDetection(now);
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
