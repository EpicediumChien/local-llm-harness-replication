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
        private ISerialConnection? _connection;
        private PacketAssembler _assembler;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoffTime;
        private TimeSpan _silenceTimeoutEnd;
        private TimeSpan _detectionStart;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _state = ConnectionState.NotStarted;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnPacketReceived;
            _nextRetryTime = TimeSpan.Zero;
            _backoffTime = _options.InitialBackoff;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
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
                    PerformDetection(now);
                    break;
                case ConnectionState.Connected:
                    CheckConnection(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    RetryConnection(now);
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _connection = null;
        }

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _backoffTime = _options.InitialBackoff;
            _nextRetryTime = now + _backoffTime;
            _silenceTimeoutEnd = now + _options.SilenceTimeout;
            _detectionStart = now;
        }

        private void PerformDetection(TimeSpan now)
        {
            var ports = _provider.GetPortNames();
            foreach (var port in ports.OrderBy(p => p))
            {
                if (_connection != null)
                {
                    _connection.Dispose();
                    _connection = null;
                }

                _connection = _provider.TryOpen(port);
                if (_connection != null)
                {
                    _state = ConnectionState.Connected;
                    _connectedPort = port;
                    _silenceTimeoutEnd = now + _options.SilenceTimeout;
                    break;
                }
            }

            if (_state == ConnectionState.Detecting && now - _detectionStart >= _options.DetectWindow)
            {
                _state = ConnectionState.WaitingToRetry;
            }
        }

        private void CheckConnection(TimeSpan now)
        {
            try
            {
                byte[] data = _connection.ReadAvailable();
                _assembler.Feed(data);
                _silenceTimeoutEnd = now + _options.SilenceTimeout;
            }
            catch (IOException)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _connection?.Dispose();
                _connection = null;
            }

            if (now > _silenceTimeoutEnd)
            {
                _state = ConnectionState.WaitingToRetry;
                _nextRetryTime = now + _backoffTime;
                _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
                _connection?.Dispose();
                _connection = null;
            }
        }

        private void RetryConnection(TimeSpan now)
        {
            if (now < _nextRetryTime) return;

            _state = ConnectionState.Detecting;
            _nextRetryTime = now + _backoffTime;
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
