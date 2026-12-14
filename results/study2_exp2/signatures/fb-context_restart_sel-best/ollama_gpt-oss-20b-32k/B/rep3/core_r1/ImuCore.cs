using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core
{
    // ----- Public contracts -------------------------------------------------

    public interface ISerialConnection : IDisposable
    {
        // Bytes received since the previous call (empty array if none).
        // Throws System.IO.IOException if the device has been removed.
        byte[] ReadAvailable();
    }

    public interface ISerialPortProvider
    {
        IReadOnlyList<string> GetPortNames();

        // Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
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

    // ----- Connection manager ------------------------------------------------

    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private readonly string[] _ports;

        private ConnectionState _state = ConnectionState.NotStarted;
        public ConnectionState State => _state;

        private string? _connectedPort;
        public string? ConnectedPort => _connectedPort;

        public bool IsWarningVisible => _state != ConnectionState.Connected;

        public event Action<byte[]>? PacketReceived;

        private TimeSpan _now;

        // Connected state
        private ISerialConnection? _connection;
        private PacketAssembler? _connectedAssembler;
        private bool _connectedPacketReceivedThisTick;
        private TimeSpan _lastPacketTime;

        // Detection state
        private ISerialConnection? _detectConnection;
        private PacketAssembler? _detectAssembler;
        private string? _detectPortName;
        private TimeSpan? _detectStart;
        private bool _detectPacketFound;
        private int _detectPortIndex;

        // Retry state
        private TimeSpan? _nextAttemptTime;
        private TimeSpan _currentBackoff;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _ports = provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToArray();
            _currentBackoff = _options.InitialBackoff;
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
            // Loop until we either succeed, run out of ports, or need to wait
            while (true)
            {
                // If we don't have an open port, try next
                if (_detectConnection == null)
                {
                    if (!TryNextPort())
                        return; // No ports left, will wait
                    continue; // Just opened, go to read
                }

                // Read from current detection port
                byte[] data;
                try
                {
                    data = _detectConnection.ReadAvailable();
                }
                catch (IOException)
                {
                    // Port failed, move to next
                    CleanupDetectConnection();
                    if (!TryNextPort())
                        return;
                    continue;
                }

                if (data.Length > 0)
                {
                    _detectAssembler!.Feed(data);
                }

                // If a packet was found during this detection attempt, connect
                if (_detectPacketFound)
                {
                    // Switch to connected state
                    _connection = _detectConnection;
                    _detectConnection = null;
                    _detectAssembler = null;
                    _detectPacketFound = false;

                    _state = ConnectionState.Connected;
                    _connectedPort = _detectPortName;
                    _lastPacketTime = _now;
                    _currentBackoff = _options.InitialBackoff;

                    _connectedAssembler = new PacketAssembler();
                    _connectedAssembler.PacketReceived += ConnectedPacketReceived;
                    return;
                }

                // Check detection window
                if (_detectStart.HasValue && _now - _detectStart.Value >= _options.DetectWindow)
                {
                    // No packet in window, try next port
                    CleanupDetectConnection();
                    if (!TryNextPort())
                        return;
                    continue;
                }

                // Nothing to do this tick
                return;
            }
        }

        private void ProcessConnected()
        {
            // Read any available data
            byte[] data;
            try
            {
                data = _connection!.ReadAvailable();
            }
            catch (IOException)
            {
                Disconnect();
                return;
            }

            if (data.Length > 0)
            {
                _connectedAssembler!.Feed(data);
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
                    _detectPacketFound = false;
                    return true;
                }
            }

            // No ports left: schedule retry
            _state = ConnectionState.WaitingToRetry;
            _nextAttemptTime = _now + _currentBackoff;
            _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));

            // Reset detection state
            _detectPortIndex = 0;
            _detectStart = null;
            CleanupDetectConnection();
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
            CleanupDetectConnection();

            _state = ConnectionState.WaitingToRetry;
            _nextAttemptTime = _now + _currentBackoff;
            _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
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
