using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core
{
    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private readonly string[] _ports;
        private readonly TimeSpan _initialBackoff;
        private readonly TimeSpan _maxBackoff;

        private ConnectionState _state = ConnectionState.NotStarted;
        public ConnectionState State => _state;

        private string? _connectedPort;
        public string? ConnectedPort => _connectedPort;

        public bool IsWarningVisible => _state != ConnectionState.Connected;

        public event Action<byte[]>? PacketReceived;

        // Current monotonic time passed to Tick
        private TimeSpan _now;

        // Connected state members
        private ISerialConnection? _connection;
        private PacketAssembler? _connectedAssembler;
        private bool _connectedPacketReceivedThisTick;
        private TimeSpan _lastPacketTime;

        // Detection state members
        private ISerialConnection? _detectConnection;
        private PacketAssembler? _detectAssembler;
        private string? _detectPortName;
        private TimeSpan? _detectStart;
        private int _detectPortIndex;
        private bool _detectPacketFound;

        // Backoff & retry
        private TimeSpan? _nextAttemptTime;
        private TimeSpan _currentBackoff;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _ports = provider.GetPortNames()
                              .OrderBy(p => p, StringComparer.Ordinal)
                              .ToArray();
            _initialBackoff = _options.InitialBackoff;
            _maxBackoff = _options.MaxBackoff;
            _currentBackoff = _initialBackoff;
        }

        public void Tick(TimeSpan now)
        {
            _now = now;

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    ProcessDetection();
                    break;

                case ConnectionState.Detecting:
                    ProcessDetection();
                    break;

                case ConnectionState.Connected:
                    ProcessConnected();
                    break;

                case ConnectionState.WaitingToRetry:
                    if (_nextAttemptTime.HasValue && now >= _nextAttemptTime.Value)
                    {
                        _state = ConnectionState.Detecting;
                        _nextAttemptTime = null;
                        _detectPortIndex = 0;
                        ProcessDetection();
                    }
                    break;
            }
        }

        private void ProcessDetection()
        {
            // Ensure a port is opened for detection
            if (_detectConnection == null)
            {
                if (!TryNextPort())
                    return; // No port to try, waiting to retry
            }

            try
            {
                byte[] data = _detectConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _detectAssembler!.Feed(data);
                }
            }
            catch (IOException)
            {
                // Read error: treat as failed port
                CleanupDetectConnection();
                if (!TryNextPort())
                    return;
                return;
            }

            // Packet found during detection
            if (_detectPacketFound)
            {
                // Move to connected state
                _connection = _detectConnection!;
                _detectConnection = null;
                _detectAssembler = null;
                _detectPacketFound = false;

                _state = ConnectionState.Connected;
                _connectedPort = _detectPortName;
                _lastPacketTime = _now;
                _currentBackoff = _initialBackoff;

                _connectedAssembler = new PacketAssembler();
                _connectedAssembler.PacketReceived += ConnectedPacketReceived;
                return;
            }

            // Check if detection window expired without a packet
            if (_now - _detectStart! >= _options.DetectWindow)
            {
                // No packet received within window
                CleanupDetectConnection();
                if (!TryNextPort())
                    return;
            }
        }

        private void ProcessConnected()
        {
            try
            {
                byte[] data = _connection!.ReadAvailable();
                if (data.Length > 0)
                {
                    _connectedAssembler!.Feed(data);
                }
            }
            catch (IOException)
            {
                Disconnect();
                return;
            }

            if (_connectedPacketReceivedThisTick)
            {
                _lastPacketTime = _now;
                _connectedPacketReceivedThisTick = false;
            }

            if (_now - _lastPacketTime >= _options.SilenceTimeout)
            {
                Disconnect();
            }
        }

        private bool TryNextPort()
        {
            while (_detectPortIndex < _ports.Length)
            {
                string port = _ports[_detectPortIndex++];
                var conn = _provider.TryOpen(port);
                if (conn != null)
                {
                    _detectConnection = conn;
                    _detectPortName = port;
                    _detectAssembler = new PacketAssembler();
                    _detectAssembler.PacketReceived += DetectPacketReceived;
                    _detectStart = _now;
                    return true;
                }
            }

            // No ports left: schedule retry
            _state = ConnectionState.WaitingToRetry;
            _nextAttemptTime = _now + _currentBackoff;
            // Double backoff, capped at MaxBackoff
            _currentBackoff = _currentBackoff * 2;
            if (_currentBackoff > _maxBackoff)
                _currentBackoff = _maxBackoff;

            _detectPortIndex = 0;
            return false;
        }

        private void DetectPacketReceived(byte[] packet)
        {
            _detectPacketFound = true;
        }

        private void ConnectedPacketReceived(byte[] packet)
        {
            _connectedPacketReceivedThisTick = true;
            PacketReceived?.Invoke(packet);
        }

        private void Disconnect()
        {
            _connection?.Dispose();
            _connection = null;
            _connectedAssembler = null;
            _connectedPort = null;

            // Reset detection context
            _detectPortIndex = 0;
            _detectStart = null;
            _detectConnection?.Dispose();
            _detectConnection = null;
            _detectAssembler = null;
            _detectPacketFound = false;

            _state = ConnectionState.WaitingToRetry;
            _nextAttemptTime = _now + _currentBackoff;
            _currentBackoff = _currentBackoff * 2;
            if (_currentBackoff > _maxBackoff)
                _currentBackoff = _maxBackoff;
        }

        private void CleanupDetectConnection()
        {
            _detectConnection?.Dispose();
            _detectConnection = null;
            _detectAssembler = null;
            _detectPacketFound = false;
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _detectConnection?.Dispose();
            _connectedAssembler = null;
            _detectAssembler = null;
            _connection = null;
            _detectConnection = null;
            PacketReceived = null;
        }
    }
}
