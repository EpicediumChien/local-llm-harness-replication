using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core
{
    public interface ISerialConnection : IDisposable
    {
        byte[] ReadAvailable(); // may throw IOException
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
        private TimeSpan? _lastPacketTime;
        private TimeSpan _currentTickTime;

        // Detection related
        private readonly List<(ISerialConnection Conn, PacketAssembler Asm)> _detectConns = new();
        private TimeSpan _detectStart;
        private TimeSpan _detectEnd;
        private int _nextPortIndex;
        private string? _candidatePort;
        private ISerialConnection? _candidateConn;
        private PacketAssembler? _candidateAsm;
        private TimeSpan _backoff = TimeSpan.Zero;
        private TimeSpan _waitingUntil;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _state != ConnectionState.Connected;
        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            _currentTickTime = now;
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetecting(now);
                    break;
                case ConnectionState.Detecting:
                    HandleDetecting(now);
                    break;
                case ConnectionState.Connected:
                    HandleConnected(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    HandleWaiting(now);
                    break;
            }
        }

        private void StartDetecting(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _detectStart = now;
            _detectEnd = now + _options.DetectWindow;
            _nextPortIndex = 0;
            _candidatePort = null;
            _candidateConn = null;
            _candidateAsm = null;
            _detectConns.Clear();
        }

        private void HandleDetecting(TimeSpan now)
        {
            // Read from already opened detection connections
            var survivors = new List<(ISerialConnection, PacketAssembler)>();
            foreach (var (conn, asm) in _detectConns)
            {
                try
                {
                    byte[] data = conn.ReadAvailable();
                    asm.Feed(data);
                    survivors.Add((conn, asm));
                }
                catch (IOException)
                {
                    conn.Dispose(); // remove broken connection
                }
            }
            _detectConns.Clear();
            _detectConns.AddRange(survivors);

            // Attempt to open new ports while window not elapsed
            var portsArray = _provider.GetPortNames().ToArray();
            Array.Sort(portsArray, StringComparer.Ordinal); // ascending ordinal order
            while (_nextPortIndex < portsArray.Length && now < _detectEnd)
            {
                string portName = portsArray[_nextPortIndex++];
                ISerialConnection? conn = null;
                try
                {
                    conn = _provider.TryOpen(portName);
                }
                catch
                {
                    // ignore; treat as failure
                }
                if (conn == null)
                {
                    continue; // try next
                }

                var asm = new PacketAssembler();
                asm.PacketReceived += data =>
                {
                    if (_state == ConnectionState.Detecting && _candidateConn == null)
                    {
                        _candidateConn = conn;
                        _candidatePort = portName;
                        _candidateAsm = asm;
                    }
                };

                _detectConns.Add((conn, asm));

                // Read any data immediately
                try
                {
                    byte[] data = conn.ReadAvailable();
                    asm.Feed(data);
                }
                catch (IOException)
                {
                    // Will be removed in next iteration
                }

                // If a candidate already found, we can connect immediately
                if (_candidateConn != null)
                {
                    ConnectCandidate(now);
                    return;
                }
            }

            // If detection window ended without candidate
            if (now >= _detectEnd)
            {
                // Cleanup detection connections
                foreach (var (conn, _) in _detectConns)
                {
                    conn.Dispose();
                }
                _detectConns.Clear();

                // Transition to waiting with backoff
                _state = ConnectionState.WaitingToRetry;
                if (_backoff == TimeSpan.Zero)
                {
                    _backoff = _options.InitialBackoff;
                }
                else
                {
                    _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
                }
                _waitingUntil = now + _backoff;
            }
        }

        private void HandleConnected(TimeSpan now)
        {
            if (_connection == null || _assembler == null)
                return; // safety

            bool packetInThisTick = false;
            try
            {
                byte[] data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                    packetInThisTick = true;
                }
            }
            catch (IOException)
            {
                // Lost connection
                TransitionToWaiting(now);
                return;
            }

            if (packetInThisTick)
            {
                _lastPacketTime = now;
            }

            // Check silence timeout
            if (_lastPacketTime.HasValue &&
                now - _lastPacketTime.Value >= _options.SilenceTimeout)
            {
                TransitionToWaiting(now);
            }
        }

        private void HandleWaiting(TimeSpan now)
        {
            if (now >= _waitingUntil)
            {
                // Start new detection
                StartDetecting(now);
            }
        }

        private void ConnectCandidate(TimeSpan now)
        {
            // Dispose previous connection if any
            _connection?.Dispose();
            _assembler?.PacketReceived -= ForwardPacket;

            // Set up new connection
            _assembler = _candidateAsm;
            _connection = _candidateConn;
            _connectedPort = _candidatePort;
            _lastPacketTime = now;
            _currentTickTime = now;

            // Forward assembler packets to external event
            _assembler.PacketReceived += ForwardPacket;

            _state = ConnectionState.Connected;

            // Reset backoff
            _backoff = TimeSpan.Zero;

            // Dispose all detection connections
            foreach (var (conn, _) in _detectConns)
            {
                conn.Dispose();
            }
            _detectConns.Clear();
        }

        private void TransitionToWaiting(TimeSpan now)
        {
            // Dispose current connection
            _connection?.Dispose();
            _connection = null;
            _assembler?.PacketReceived -= ForwardPacket;
            _assembler = null;
            _connectedPort = null;
            _lastPacketTime = null;

            // Transition to waiting with backoff
            _state = ConnectionState.WaitingToRetry;
            if (_backoff == TimeSpan.Zero)
            {
                _backoff = _options.InitialBackoff;
            }
            else
            {
                _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            }
            _waitingUntil = now + _backoff;
        }

        private void ForwardPacket(byte[] packet)
        {
            // Update last packet time to the time of this tick
            _lastPacketTime = _currentTickTime;
            PacketReceived?.Invoke(packet);
        }

        public void Dispose()
        {
            _connection?.Dispose();
            _connection = null;
            _assembler?.PacketReceived -= ForwardPacket;
            _assembler = null;
            foreach (var (conn, _) in _detectConns)
            {
                conn.Dispose();
            }
            _detectConns.Clear();
        }
    }
}
