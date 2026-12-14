using System;
using System.Collections.Generic;
using System.Linq;

namespace Imu.Core
{
    public interface ISerialConnection : IDisposable
    {
        byte[] ReadAvailable();
    }

    public interface ISerialPortProvider
    {
        IReadOnlyList<string> GetPortNames();
        ISerialConnection? TryOpen(string portName);
    }

    public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

    public sealed class ConnectionOptions
    {
        public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
        public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
        public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
        public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
    }

    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private ConnectionState _state;
        private string? _connectedPort;
        private bool _isWarningVisible;
        private ISerialConnection? _currentConnection;
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoff;
        private PacketAssembler _packetAssembler;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _state = ConnectionState.NotStarted;
            _isWarningVisible = true;
            _packetAssembler = new PacketAssembler();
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
                    ContinueDetection(now);
                    break;
                case ConnectionState.Connected:
                    MonitorConnection(now);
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

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _connectedPort = null;
            _isWarningVisible = true;
            _backoff = _options.InitialBackoff;
            _nextRetryTime = now;
            _lastPacketTime = now;

            foreach (var port in _provider.GetPortNames())
            {
                var connection = _provider.TryOpen(port);
                if (connection != null)
                {
                    _currentConnection = connection;
                    _connectedPort = port;
                    _state = ConnectionState.Connected;
                    _lastPacketTime = now;
                    break;
                }
            }
        }

        private void ContinueDetection(TimeSpan now)
        {
            if (_state != ConnectionState.Detecting) return;

            if (_connectedPort != null)
            {
                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    _state = ConnectionState.WaitingToRetry;
                    _isWarningVisible = true;
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                }
                else
                {
                    _isWarningVisible = false;
                }
                return;
            }

            if (now >= _nextRetryTime)
            {
                _nextRetryTime = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                StartDetection(now);
            }
        }

        private void MonitorConnection(TimeSpan now)
        {
            if (_state != ConnectionState.Connected) return;

            try
            {
                var data = _currentConnection.ReadAvailable();
                _packetAssembler.Feed(data);
                _lastPacketTime = now;
                _isWarningVisible = false;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _isWarningVisible = true;
                _currentConnection?.Dispose();
                _currentConnection = null;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            if (_state != ConnectionState.WaitingToRetry) return;

            if (now >= _nextRetryTime)
            {
                _nextRetryTime = now + _backoff;
                _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                StartDetection(now);
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
