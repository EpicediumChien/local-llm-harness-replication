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
        private readonly PacketAssembler _assembler = new();

        private ConnectionState _state = ConnectionState.NotStarted;
        private string? _connectedPort;
        private string? _candidatePort;
        private ISerialConnection? _connection;

        private TimeSpan _currentBackoff;
        private TimeSpan _waitStart;
        private TimeSpan _detectStart;
        private TimeSpan _lastPacketTime = TimeSpan.Zero;

        private int _consecutiveFailures = 0;

        private string[]? _ports;
        private int _scanIndex;

        private TimeSpan _tickNow;

        public event Action<byte[]>? PacketReceived;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _currentBackoff = _options.InitialBackoff;
            _assembler.PacketReceived += OnPacketReceived;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible =>
            _state != ConnectionState.Connected ||
            (_state == ConnectionState.Connected && _tickNow - _lastPacketTime >= _options.SilenceTimeout);

        public void Tick(TimeSpan now)
        {
            _tickNow = now;
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    break;
                case ConnectionState.Detecting:
                    ProcessDetection(now);
                    break;
                case ConnectionState.Connected:
                    ProcessConnected(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now - _waitStart >= _currentBackoff)
                    {
                        StartDetection(now);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _assembler.PacketReceived -= OnPacketReceived;
            CloseConnection();
        }

        private void StartDetection(TimeSpan now)
        {
            _ports = _provider.GetPortNames()
                               .OrderBy(p => p, StringComparer.Ordinal)
                               .ToArray();
            _scanIndex = 0;
            _candidatePort = null;
            _state = ConnectionState.Detecting;
            ProcessDetection(now);
        }

        private void ProcessDetection(TimeSpan now)
        {
            if (_ports == null) return;

            while (true)
            {
                // If no connection yet, try next port
                if (_connection == null)
                {
                    if (_scanIndex >= _ports.Length)
                    {
                        // All ports tried without success
                        _ports = null;
                        _waitStart = now;
                        // Increment failure counter and double backoff if needed
                        _consecutiveFailures++;
                        if (_consecutiveFailures > 1)
                        {
                            _currentBackoff = TimeSpan.FromSeconds(
                                Math.Min(_currentBackoff.TotalSeconds * 2, _options.MaxBackoff.TotalSeconds));
                        }
                        _state = ConnectionState.WaitingToRetry;
                        return;
                    }

                    string port = _ports[_scanIndex++];
                    var conn = _provider.TryOpen(port);
                    if (conn == null)
                    {
                        // Skip failed open and continue with next port
                        continue;
                    }

                    _connection = conn;
                    _candidatePort = port;
                    _detectStart = now;
                }

                // Read data from current connection
                byte[] data;
                try
                {
                    data = _connection.ReadAvailable();
                }
                catch (IOException)
                {
                    // Read error during detection: skip this port, try next in same tick
                    CloseConnection();
                    continue;
                }

                _assembler.Feed(data);

                // If detection window elapsed without packet, close and try next port
                if (now - _detectStart >= _options.DetectWindow)
                {
                    CloseConnection();
                    continue;
                }

                // No packet yet, wait for next tick
                break;
            }
        }

        private void ProcessConnected(TimeSpan now)
        {
            if (_connection == null) return;
            try
            {
                byte[] data = _connection.ReadAvailable();
                _assembler.Feed(data);
            }
            catch (IOException)
            {
                HandleDisconnect(now);
            }
        }

        private void HandleDisconnect(TimeSpan now)
        {
            CloseConnection();
            _waitStart = now;
            _consecutiveFailures++;
            if (_consecutiveFailures > 1)
            {
                _currentBackoff = TimeSpan.FromSeconds(
                    Math.Min(_currentBackoff.TotalSeconds * 2, _options.MaxBackoff.TotalSeconds));
            }
            _state = ConnectionState.WaitingToRetry;
        }

        private void CloseConnection()
        {
            _connection?.Dispose();
            _connection = null;
            _candidatePort = null;
            _connectedPort = null;
        }

        private void OnPacketReceived(byte[] packet)
        {
            _lastPacketTime = _tickNow;
            if (_state == ConnectionState.Detecting)
            {
                _state = ConnectionState.Connected;
                _connectedPort = _candidatePort;
                _candidatePort = null;
                _consecutiveFailures = 0;
            }
            PacketReceived?.Invoke(packet);
        }
    }
}
