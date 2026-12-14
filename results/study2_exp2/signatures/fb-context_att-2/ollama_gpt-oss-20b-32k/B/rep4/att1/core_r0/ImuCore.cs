using System;
using System.Collections.Generic;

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
        private string? _connectedPort;
        private ISerialConnection? _connection;
        private PacketAssembler? _assembler;

        private TimeSpan? _detectStart;
        private string[] _ports = Array.Empty<string>();
        private int _portIndex;

        private TimeSpan _backoffDuration;
        private TimeSpan? _backoffEnd;
        private TimeSpan? _lastPacketTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
            _backoffDuration = _options.InitialBackoff;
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
                    ProcessDetectionTick(now);
                    break;
                case ConnectionState.Connected:
                    ProcessConnectedTick(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
                    {
                        StartDetection(now);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            CleanupConnection();
        }

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _connectedPort = null;
            _detectStart = now;
            _portIndex = 0;
            _ports = _provider.GetPortNames().ToArray();
            Array.Sort(_ports, StringComparer.Ordinal);
            CleanupConnection();
        }

        private void ProcessDetectionTick(TimeSpan now)
        {
            // Ensure we have a connection
            while (_connection == null && _state == ConnectionState.Detecting)
            {
                if (_portIndex >= _ports.Length)
                {
                    // No more ports, detection failed
                    CleanupConnection();
                    SetStateWaitingToRetry(now);
                    return;
                }

                string portName = _ports[_portIndex++];
                var conn = _provider.TryOpen(portName);
                if (conn == null)
                {
                    // Try next port in same tick
                    continue;
                }

                _connection = conn;
                _assembler = new PacketAssembler();
                break;
            }

            if (_connection == null)
            {
                return; // No connection to work with
            }

            // Read data
            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                // Read error, treat as failure
                CleanupConnection();
                ProcessDetectionTick(now); // retry immediately
                return;
            }

            bool packetDetected = false;
            void PacketHandler(byte[] p) => packetDetected = true;

            if (_assembler != null)
            {
                _assembler.PacketReceived += PacketHandler;
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                }
                _assembler.PacketReceived -= PacketHandler;
            }

            if (packetDetected)
            {
                // Connection established
                _connectedPort = _ports[_portIndex - 1];
                _lastPacketTime = now;
                // Reset backoff
                _backoffDuration = _options.InitialBackoff;
                _backoffEnd = null;
                _state = ConnectionState.Connected;
                // No need to keep the temporary handler; next ticks will use a per-tick handler
                return;
            }

            // Check detection window timeout
            if (now - _detectStart.Value >= _options.DetectWindow)
            {
                CleanupConnection();
                SetStateWaitingToRetry(now);
                return;
            }
        }

        private void ProcessConnectedTick(TimeSpan now)
        {
            if (_connection == null || _assembler == null)
            {
                // Should not happen, but handle gracefully
                SetStateWaitingToRetry(now);
                return;
            }

            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                // Connection lost
                CleanupConnection();
                SetStateWaitingToRetry(now);
                return;
            }

            var packets = new List<byte[]>();
            void PacketHandler(byte[] p) => packets.Add(p);

            _assembler.PacketReceived += PacketHandler;
            if (data.Length > 0)
            {
                _assembler.Feed(data);
            }
            _assembler.PacketReceived -= PacketHandler;

            if (packets.Count > 0)
            {
                _lastPacketTime = now;
                foreach (var pkt in packets)
                {
                    PacketReceived?.Invoke(pkt);
                }
            }

            // Check silence timeout
            if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
            {
                CleanupConnection();
                SetStateWaitingToRetry(now);
            }
        }

        private void SetStateWaitingToRetry(TimeSpan now)
        {
            _state = ConnectionState.WaitingToRetry;
            _connectedPort = null;
            _backoffEnd = now + _backoffDuration;
            // Double backoff for next attempt, capped at MaxBackoff
            long newTicks = Math.Min(_options.MaxBackoff.Ticks, _backoffDuration.Ticks * 2);
            _backoffDuration = TimeSpan.FromTicks(newTicks);
            CleanupConnection();
        }

        private void CleanupConnection()
        {
            if (_connection != null)
            {
                _connection.Dispose();
                _connection = null;
            }
            _assembler = null;
        }
    }
}
