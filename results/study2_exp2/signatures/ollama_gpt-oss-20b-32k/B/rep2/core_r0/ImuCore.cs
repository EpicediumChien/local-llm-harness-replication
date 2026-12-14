using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core
{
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
        private ISerialConnection? _currentConnection;
        private string? _currentPortName;
        private TimeSpan _currentBackoff;
        private TimeSpan? _backoffStart;
        private TimeSpan _detectionStart;
        private List<string>? _detectPorts;
        private int _detectIndex;
        private readonly PacketAssembler _assembler = new PacketAssembler();
        private readonly List<byte[]> _packetBuffer = new List<byte[]>();

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
            _currentBackoff = _options.InitialBackoff;
            _assembler.PacketReceived += pkt => _packetBuffer.Add(pkt);
        }

        public ConnectionState State => _state;

        public string? ConnectedPort => _state == ConnectionState.Connected ? _currentPortName : null;

        public bool IsWarningVisible => _state != ConnectionState.Connected;

        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            if (now < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(now));

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    ResetDetection(now);
                    ProcessDetect(now);
                    break;

                case ConnectionState.Detecting:
                    ProcessDetect(now);
                    break;

                case ConnectionState.Connected:
                    ProcessConnected(now);
                    break;

                case ConnectionState.WaitingToRetry:
                    ProcessWaiting(now);
                    break;
            }
        }

        public void Dispose()
        {
            _currentConnection?.Dispose();
            _currentConnection = null;
        }

        #region Private Helpers

        private void ResetDetection(TimeSpan now)
        {
            _detectPorts = null; // will be set lazily
            _detectIndex = 0;
            _currentPortName = null;
            _detectionStart = now;
        }

        private void TransitionToWaiting(TimeSpan now)
        {
            _currentConnection?.Dispose();
            _currentConnection = null;
            _currentPortName = null;
            _detectPorts = null;
            _detectIndex = 0;
            _state = ConnectionState.WaitingToRetry;
            _backoffStart = now;
            // double backoff for next attempt
            long newTicks = _currentBackoff.Ticks * 2;
            long maxTicks = _options.MaxBackoff.Ticks;
            _currentBackoff = TimeSpan.FromTicks(newTicks > maxTicks ? maxTicks : newTicks);
        }

        private void ProcessDetect(TimeSpan now)
        {
            // Ensure detection list is initialized
            if (_detectPorts == null)
            {
                _detectPorts = _provider.GetPortNames()
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
            }

            // If there is no port yet opened, try to open next one
            if (_currentConnection == null)
            {
                if (_detectIndex >= _detectPorts.Count)
                {
                    // No ports left, fail detection
                    TransitionToWaiting(now);
                    return;
                }

                string port = _detectPorts[_detectIndex];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // Failed to open, try next port
                    _detectIndex++;
                    // retry immediately in same tick
                    ProcessDetect(now);
                    return;
                }

                // Opened successfully
                _currentConnection = conn;
                _currentPortName = port;
                _detectionStart = now;
                _packetBuffer.Clear();
            }

            // Read from the current connection
            try
            {
                var bytes = _currentConnection.ReadAvailable();
                _assembler.Feed(bytes);
            }
            catch (IOException)
            {
                // Read error during detection; treat as failure
                _currentConnection.Dispose();
                _currentConnection = null;
                _detectIndex++;
                ProcessDetect(now);
                return;
            }

            if (_packetBuffer.Count > 0)
            {
                // Received a valid packet -> connect
                _state = ConnectionState.Connected;
                _currentBackoff = _options.InitialBackoff;
                _backoffStart = null;
                // Reset detection list for next time
                _detectPorts = null;
                _detectIndex = 0;
                _lastPacketTime = now;
                // Do not raise event yet; it will be raised on next Tick via Connected state
                return;
            }

            // No packet yet; check timeout
            if (now - _detectionStart >= _options.DetectWindow)
            {
                // Timeout, close and try next port
                _currentConnection.Dispose();
                _currentConnection = null;
                _detectIndex++;
                ProcessDetect(now);
                return;
            }

            // Still within window, keep detecting
        }

        private TimeSpan _lastPacketTime = TimeSpan.Zero;

        private void ProcessConnected(TimeSpan now)
        {
            if (_currentConnection == null)
            {
                TransitionToWaiting(now);
                return;
            }

            _packetBuffer.Clear();
            try
            {
                var bytes = _currentConnection.ReadAvailable();
                _assembler.Feed(bytes);
            }
            catch (IOException)
            {
                TransitionToWaiting(now);
                return;
            }

            if (_packetBuffer.Count > 0)
            {
                _lastPacketTime = now;
                foreach (var pkt in _packetBuffer)
                    PacketReceived?.Invoke(pkt);
            }

            if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                TransitionToWaiting(now);
            }
        }

        private void ProcessWaiting(TimeSpan now)
        {
            if (!_backoffStart.HasValue) return; // safety
            if (now - _backoffStart >= _currentBackoff)
            {
                // Backoff elapsed, start detection again
                ResetDetection(now);
                _state = ConnectionState.Detecting;
                ProcessDetect(now);
            }
        }

        #endregion
    }
}
