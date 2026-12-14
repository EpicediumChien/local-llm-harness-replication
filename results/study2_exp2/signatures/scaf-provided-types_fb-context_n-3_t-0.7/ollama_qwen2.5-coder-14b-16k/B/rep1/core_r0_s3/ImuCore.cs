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
        private ISerialConnection? _connection;
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _lastAttemptTime;
        private TimeSpan _backoffTime;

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
                    _lastAttemptTime = now;
                    StartDetection(now);
                    break;

                case ConnectionState.Detecting:
                    if (now - _lastAttemptTime >= _options.DetectWindow)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _backoffTime = _options.InitialBackoff;
                        _isWarningVisible = true;
                    }
                    break;

                case ConnectionState.Connected:
                    if (now - _lastPacketTime >= _options.SilenceTimeout)
                    {
                        _state = ConnectionState.WaitingToRetry;
                        _backoffTime = _options.InitialBackoff;
                        _isWarningVisible = true;
                        _connection?.Dispose();
                        _connection = null;
                    }
                    else
                    {
                        try
                        {
                            byte[] data = _connection.ReadAvailable();
                            _packetAssembler.Feed(data);
                            if (data.Length > 0)
                            {
                                _lastPacketTime = now;
                                _isWarningVisible = false;
                            }
                        }
                        catch (IOException)
                        {
                            _state = ConnectionState.WaitingToRetry;
                            _backoffTime = _options.InitialBackoff;
                            _isWarningVisible = true;
                            _connection?.Dispose();
                            _connection = null;
                        }
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now - _lastAttemptTime >= _backoffTime)
                    {
                        _state = ConnectionState.Detecting;
                        _lastAttemptTime = now;
                        StartDetection(now);
                        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                    }
                    break;
            }
        }

        private void StartDetection(TimeSpan now)
        {
            _lastPacketTime = now;
            foreach (string port in _provider.GetPortNames())
            {
                _connection = _provider.TryOpen(port);
                if (_connection != null)
                {
                    _connectedPort = port;
                    _state = ConnectionState.Connected;
                    _isWarningVisible = false;
                    break;
                }
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}
