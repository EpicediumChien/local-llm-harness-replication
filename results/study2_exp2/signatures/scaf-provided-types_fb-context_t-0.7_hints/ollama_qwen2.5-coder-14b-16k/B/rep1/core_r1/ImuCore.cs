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
        private ISerialConnection? _currentConnection;
        private PacketAssembler _packetAssembler;
        private TimeSpan _nextDetectionTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoff;
        private bool _isWarningVisible;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _state = ConnectionState.NotStarted;
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _isWarningVisible = true;
            _backoff = _options.InitialBackoff;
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
                _nextDetectionTime = now + _options.DetectWindow;
                _backoff = _options.InitialBackoff;
            }

            if (_state == ConnectionState.Detecting)
            {
                if (now >= _nextDetectionTime)
                {
                    DetectPort(now);
                }
            }

            if (_state == ConnectionState.Connected)
            {
                try
                {
                    byte[] data = _currentConnection!.ReadAvailable();
                    _packetAssembler.Feed(data);
                }
                catch (IOException)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _nextRetryTime = now + _backoff;
                    _backoff = _backoff > _options.MaxBackoff ? _options.MaxBackoff : _backoff * 2;
                    _isWarningVisible = true;
                    _currentConnection.Dispose();
                    _currentConnection = null;
                }
            }

            if (_state == ConnectionState.WaitingToRetry)
            {
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    _nextDetectionTime = now + _options.DetectWindow;
                }
            }
        }

        public void Dispose()
        {
            _currentConnection?.Dispose();
        }

        private void DetectPort(TimeSpan now)
        {
            foreach (string portName in _provider.GetPortNames())
            {
                ISerialConnection? connection = _provider.TryOpen(portName);
                if (connection == null) continue;

                try
                {
                    _packetAssembler.Feed(connection.ReadAvailable());
                    if (_packetAssembler.PacketReceived != null)
                    {
                        _state = ConnectionState.Connected;
                        _connectedPort = portName;
                        _currentConnection = connection;
                        _isWarningVisible = false;
                        _backoff = _options.InitialBackoff;
                        break;
                    }
                }
                catch (IOException)
                {
                    connection.Dispose();
                }
            }

            if (_state == ConnectionState.Detecting)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoff;
                _backoff = _backoff > _options.MaxBackoff ? _options.MaxBackoff : _backoff * 2;
                _isWarningVisible = true;
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
