using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core
{
    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;
        private readonly List<string> _portsSorted = new();
        private readonly PacketAssembler _assembler = new();

        private ISerialConnection? _connection;
        private string? _currentPortName;

        private TimeSpan? _detectionStartTime;
        private TimeSpan? _lastPacketTime;
        private TimeSpan _backoff;
        private TimeSpan _nextRetryTime;
        private int _currentPortIndex;

        private TimeSpan _currentTickTime;

        public ConnectionState State { get; private set; } = ConnectionState.NotStarted;
        public string? ConnectedPort => State == ConnectionState.Connected ? _currentPortName : null;
        public bool IsWarningVisible => State != ConnectionState.Connected;

        public event Action<byte[]>? PacketReceived;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
            _backoff = _options.InitialBackoff;
            _assembler.PacketReceived += OnAssemblerPacketReceived;
        }

        private void OnAssemblerPacketReceived(byte[] packet)
        {
            // Use the current tick time recorded before feeding
            if (State == ConnectionState.Detecting)
            {
                TransitionToConnected();
                PacketReceived?.Invoke(packet);
            }
            else if (State == ConnectionState.Connected)
            {
                _lastPacketTime = _currentTickTime;
                PacketReceived?.Invoke(packet);
            }
        }

        private void TransitionToConnected()
        {
            State = ConnectionState.Connected;
            _backoff = _options.InitialBackoff;
            _lastPacketTime = _currentTickTime;
        }

        private void TransitionToWaiting(TimeSpan now)
        {
            CloseConnection();
            State = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            _backoff = TimeSpan.Min(_backoff * 2, _options.MaxBackoff);
        }

        private void CloseConnection()
        {
            _connection?.Dispose();
            _connection = null;
            _currentPortName = null;
        }

        private void StartDetection(TimeSpan now)
        {
            _currentPortIndex = 0;
            MoveToNextPort(now);
        }

        private void MoveToNextPort(TimeSpan now)
        {
            CloseConnection();

            // Sort ports once when starting detection
            if (_portsSorted.Count == 0)
            {
                _portsSorted.AddRange(_provider.GetPortNames());
                _portsSorted.Sort(StringComparer.Ordinal);
            }

            while (_currentPortIndex < _portsSorted.Count)
            {
                var portName = _portsSorted[_currentPortIndex++];
                var conn = _provider.TryOpen(portName);
                if (conn != null)
                {
                    _connection = conn;
                    _currentPortName = portName;
                    _detectionStartTime = now;
                    State = ConnectionState.Detecting;
                    return;
                }
            }

            // No ports succeeded
            TransitionToWaiting(now);
        }

        public void Tick(TimeSpan now)
        {
            _currentTickTime = now;

            switch (State)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetryTime)
                    {
                        // Reset port list for new detection
                        _portsSorted.Clear();
                        StartDetection(now);
                    }
                    break;

                case ConnectionState.Detecting:
                    HandleDetectionTick(now);
                    break;

                case ConnectionState.Connected:
                    HandleConnectedTick(now);
                    break;
            }
        }

        private void HandleDetectionTick(TimeSpan now)
        {
            if (_connection == null) return; // Shouldn't happen

            try
            {
                var data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                    // PacketReceived handler may have switched to Connected
                    if (State != ConnectionState.Detecting)
                        return;
                }
            }
            catch (IOException)
            {
                // Read error: try next port immediately
                MoveToNextPort(now);
                return;
            }

            if (_detectionStartTime.HasValue && now - _detectionStartTime.Value >= _options.DetectWindow)
            {
                // Timeout for this port
                MoveToNextPort(now);
            }
        }

        private void HandleConnectedTick(TimeSpan now)
        {
            if (_connection == null) return; // Shouldn't happen

            try
            {
                var data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                }
            }
            catch (IOException)
            {
                TransitionToWaiting(now);
                return;
            }

            if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
            {
                TransitionToWaiting(now);
            }
        }

        public void Dispose()
        {
            CloseConnection();
            _assembler.PacketReceived -= OnAssemblerPacketReceived;
        }
    }

    // Extension for TimeSpan arithmetic
    internal static class TimeSpanExtensions
    {
        public static TimeSpan Min(TimeSpan a, TimeSpan b) => a <= b ? a : b;
    }
}
