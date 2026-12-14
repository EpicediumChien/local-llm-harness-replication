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
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastActivity;
        private TimeSpan _nextRetry;
        private string? _detectedPort;
        private bool _isWarningVisible;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
            _isWarningVisible = true;
        }

        private ConnectionState _state;
        public ConnectionState State => _state;

        public string? ConnectedPort => _state == ConnectionState.Connected ? _detectedPort : null;

        public bool IsWarningVisible => _isWarningVisible;

        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    _nextRetry = now;
                    break;

                case ConnectionState.Detecting:
                    if (now >= _nextRetry)
                    {
                        DetectPort(now);
                    }
                    break;

                case ConnectionState.Connected:
                    if (now - _lastActivity >= _options.SilenceTimeout)
                    {
                        _state = ConnectionState.WaitingToRetry;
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
                                _lastActivity = now;
                            }
                        }
                        catch (IOException)
                        {
                            _state = ConnectionState.WaitingToRetry;
                            _isWarningVisible = true;
                            _connection?.Dispose();
                            _connection = null;
                        }
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetry)
                    {
                        _state = ConnectionState.Detecting;
                        _isWarningVisible = true;
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _packetAssembler.PacketReceived -= OnPacketReceived;
        }

        private void DetectPort(TimeSpan now)
        {
            _detectedPort = null;
            foreach (string portName in _provider.GetPortNames())
            {
                ISerialConnection? connection = _provider.TryOpen(portName);
                if (connection != null)
                {
                    _connection = connection;
                    _detectedPort = portName;
                    _lastActivity = now;
                    _state = ConnectionState.Connected;
                    _isWarningVisible = false;
                    _nextRetry = now + _options.InitialBackoff;
                    break;
                }
            }

            if (_detectedPort == null)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _nextRetry = now + _options.InitialBackoff;
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
