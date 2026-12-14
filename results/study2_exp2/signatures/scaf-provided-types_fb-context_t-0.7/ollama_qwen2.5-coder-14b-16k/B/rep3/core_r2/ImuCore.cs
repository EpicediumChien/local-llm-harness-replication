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
        private ISerialConnection? _currentConnection;
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _backoff;
        private string? _detectedPort;
        private TimeSpan _detectEndTime;
        private ConnectionState _state;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
            _backoff = _options.InitialBackoff;
        }

        public ConnectionState State => _state;

        public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

        private string? _connectedPort;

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
                    DetectPort(now);
                    break;
                case ConnectionState.Connected:
                    ReadFromConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    RetryConnection(now);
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
            _backoff = _options.InitialBackoff;
            _detectEndTime = now + _options.DetectWindow;
            _detectedPort = null;
        }

        private void DetectPort(TimeSpan now)
        {
            foreach (var portName in _provider.GetPortNames())
            {
                if (_detectedPort != null) break;
                var connection = _provider.TryOpen(portName);
                if (connection != null)
                {
                    _currentConnection = connection;
                    _connectedPort = portName;
                    _state = ConnectionState.Connected;
                    _lastPacketTime = now;
                    _isWarningVisible = false;
                    break;
                }
            }

            if (_state == ConnectionState.Detecting && now >= _detectEndTime)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
            }
        }

        private void ReadFromConnection(TimeSpan now)
        {
            try
            {
                byte[] data = _currentConnection.ReadAvailable();
                _packetAssembler.Feed(data);
                if (data.Length > 0)
                {
                    _lastPacketTime = now;
                    _isWarningVisible = false;
                }
                else if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                }
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            if (now >= _backoff)
            {
                StartDetection(now);
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
