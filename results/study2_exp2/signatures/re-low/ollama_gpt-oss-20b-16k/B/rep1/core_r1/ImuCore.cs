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

        private ConnectionState _state = ConnectionState.NotStarted;
        public ConnectionState State => _state;

        private string? _connectedPort;
        public string? ConnectedPort => _connectedPort;

        private bool _isWarningVisible = true;
        public bool IsWarningVisible => _isWarningVisible;

        public event Action<byte[]>? PacketReceived;

        private ISerialConnection? _connection;
        private readonly PacketAssembler _assembler = new();
        private TimeSpan? _lastPacketTime;

        // Detection
        private IReadOnlyList<string> _sortedPorts = Array.Empty<string>();
        private int _detectIndex;
        private TimeSpan? _detectStart;

        // Backoff
        private TimeSpan _currentBackoff;
        private TimeSpan _nextBackoff;
        private TimeSpan? _nextRetryTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
            _currentBackoff = _options.InitialBackoff;
            _nextBackoff = _options.InitialBackoff;
            _assembler.PacketReceived += AssemblerPacketReceived;
        }

        private void AssemblerPacketReceived(byte[] packet)
        {
            if (_state == ConnectionState.Connected)
            {
                _lastPacketTime = TimeSpan.Zero; // reset on packet
                PacketReceived?.Invoke(packet);
            }
            else if (_state == ConnectionState.Detecting && _connection != null)
            {
                // Successful detection via packet
                _connectedPort = _sortedPorts[_detectIndex - 1];
                _state = ConnectionState.Connected;
                _lastPacketTime = TimeSpan.Zero;
                _isWarningVisible = false;
                _assembler.PacketReceived -= AssemblerPacketReceived; // keep only once
                _assembler.PacketReceived += AssemblerPacketReceived; // re‑attach for future packets
            }
        }

        public void Tick(TimeSpan now)
        {
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    BeginDetection(now);
                    break;
                case ConnectionState.Detecting:
                    ProcessDetection(now);
                    break;
                case ConnectionState.Connected:
                    ProcessConnected(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    ProcessWaiting(now);
                    break;
            }
        }

        private void BeginDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _sortedPorts = _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToArray();
            _detectIndex = 0;
            _detectStart = now;
            _currentBackoff = _options.InitialBackoff;
            _nextBackoff = _options.InitialBackoff;
            _nextRetryTime = null;
            DisposeConnection();
            _isWarningVisible = true;
        }

        private void ProcessDetection(TimeSpan now)
        {
            // Open next port if none currently open
            while (_detectIndex < _sortedPorts.Count && _connection == null)
            {
                string port = _sortedPorts[_detectIndex++];
                try
                {
                    _connection = _provider.TryOpen(port);
                }
                catch
                {
                    _connection = null;
                }
            }

            if (_connection == null)
            {
                // No ports left to try in this window
                if (now - _detectStart >= _options.DetectWindow)
                    DetectionFailed(now);
                return;
            }

            // Read from the opened port
            try
            {
                byte[] data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                }
            }
            catch (IOException)
            {
                // Device removed during detection
                DisposeConnection();
                _connection = null;
                // Try next port in same tick
                ProcessDetection(now);
                return;
            }

            // If state changed to Connected by packet event, stop detection
            if (_state == ConnectionState.Connected)
                return;

            // If time window expired, fail detection
            if (now - _detectStart >= _options.DetectWindow)
                DetectionFailed(now);
        }

        private void DetectionFailed(TimeSpan now)
        {
            DisposeConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _currentBackoff;
            _nextBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _connectedPort = null;
            _isWarningVisible = true;
        }

        private void ProcessConnected(TimeSpan now)
        {
            // Read data if any
            try
            {
                byte[] data = _connection?.ReadAvailable() ?? Array.Empty<byte>();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                    _lastPacketTime = TimeSpan.Zero;
                }
            }
            catch (IOException)
            {
                // Lost connection
                HandleConnectionLoss(now);
                return;
            }

            // Check silence timeout
            if (_lastPacketTime.HasValue && now - _lastPacketTime >= _options.SilenceTimeout)
            {
                HandleConnectionLoss(now);
            }
        }

        private void HandleConnectionLoss(TimeSpan now)
        {
            DisposeConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _currentBackoff;
            _nextBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _connectedPort = null;
            _isWarningVisible = true;
        }

        private void ProcessWaiting(TimeSpan now)
        {
            if (_nextRetryTime.HasValue && now >= _nextRetryTime.Value)
            {
                _currentBackoff = _nextBackoff;
                BeginDetection(now);
            }
        }

        public void Dispose()
        {
            DisposeConnection();
            _assembler.PacketReceived -= AssemblerPacketReceived;
        }

        private void DisposeConnection()
        {
            _connection?.Dispose();
            _connection = null;
        }
    }
}
