using System;
using System.Collections.Generic;
using System.IO;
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
        private readonly PacketAssembler _assembler = new PacketAssembler();

        private ConnectionState _state = ConnectionState.NotStarted;
        private string? _connectedPort;
        private bool _isWarningVisible = true;

        private ISerialConnection? _connection;
        private string? _currentPortName;
        private TimeSpan? _detectionStart;
        private readonly List<string> _ports = new();
        private int _portIndex;

        private TimeSpan _currentBackoff = TimeSpan.Zero;
        private TimeSpan _nextAttemptTime = TimeSpan.Zero;
        private TimeSpan? _lastPacketTime;
        private TimeSpan? _currentTickTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _isWarningVisible;
        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            _currentTickTime = now;

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    TransitionToDetecting();
                    // fall through
                    goto case ConnectionState.Detecting;

                case ConnectionState.Detecting:
                    HandleDetecting(now);
                    break;

                case ConnectionState.Connected:
                    HandleConnected(now);
                    break;

                case ConnectionState.WaitingToRetry:
                    HandleWaitingToRetry(now);
                    break;
            }
        }

        private void TransitionToDetecting()
        {
            _state = ConnectionState.Detecting;
            _isWarningVisible = true;
            _ports.Clear();
            _ports.AddRange(_provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal));
            _portIndex = 0;
            _detectionStart = null;
        }

        private void HandleDetecting(TimeSpan now)
        {
            if (_connection == null)
            {
                if (!AttemptOpenNextPort(now))
                {
                    // No ports available or all failed to open
                    LostConnection(now);
                    return;
                }
            }

            if (_connection != null)
            {
                try
                {
                    var data = _connection.ReadAvailable();
                    if (data.Length > 0)
                        _assembler.Feed(data);
                }
                catch (IOException)
                {
                    // Immediate failure, try next port
                    CloseConnection();
                    if (!AttemptOpenNextPort(now))
                    {
                        LostConnection(now);
                        return;
                    }
                }
            }

            if (_connection != null && _detectionStart.HasValue &&
                now - _detectionStart > _options.DetectWindow)
            {
                // Detection window elapsed without packet
                CloseConnection();
                if (!AttemptOpenNextPort(now))
                {
                    LostConnection(now);
                }
            }
        }

        private void HandleConnected(TimeSpan now)
        {
            try
            {
                var data = _connection!.ReadAvailable();
                if (data.Length > 0)
                    _assembler.Feed(data);
            }
            catch (IOException)
            {
                LostConnection(now);
                return;
            }

            if (_lastPacketTime.HasValue && now - _lastPacketTime > _options.SilenceTimeout)
            {
                LostConnection(now);
                return;
            }
        }

        private void HandleWaitingToRetry(TimeSpan now)
        {
            if (now >= _nextAttemptTime)
            {
                TransitionToDetecting();
                if (!AttemptOpenNextPort(now))
                {
                    LostConnection(now);
                }
            }
        }

        private bool AttemptOpenNextPort(TimeSpan now)
        {
            while (_portIndex < _ports.Count)
            {
                var portName = _ports[_portIndex];
                _portIndex++;
                var conn = _provider.TryOpen(portName);
                if (conn == null)
                {
                    continue;
                }

                _connection = conn;
                _currentPortName = portName;
                _assembler.PacketReceived += OnAssemblerPacketReceived;
                _detectionStart = now;
                return true;
            }
            return false;
        }

        private void OnAssemblerPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);

            if (_state == ConnectionState.Detecting)
            {
                _connectedPort = _currentPortName;
                _state = ConnectionState.Connected;
                _isWarningVisible = false;
            }

            _lastPacketTime = _currentTickTime ?? _lastPacketTime ?? TimeSpan.Zero;
        }

        private void LostConnection(TimeSpan now)
        {
            CloseConnection();
            _state = ConnectionState.WaitingToRetry;
            _isWarningVisible = true;
            _connectedPort = null;
            _lastPacketTime = null;

            if (_currentBackoff == TimeSpan.Zero)
                _currentBackoff = _options.InitialBackoff;
            else
            {
                _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
            }

            _nextAttemptTime = now + _currentBackoff;
        }

        private void CloseConnection()
        {
            if (_connection != null)
            {
                _assembler.PacketReceived -= OnAssemblerPacketReceived;
                _connection.Dispose();
                _connection = null;
                _currentPortName = null;
                _detectionStart = null;
            }
        }

        public void Dispose()
        {
            CloseConnection();
            _state = ConnectionState.NotStarted;
        }
    }
}
