using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core
{
    public interface ISerialConnection : IDisposable
    {
        byte[] ReadAvailable(); // Throws IOException if device removed
    }

    public interface ISerialPortProvider
    {
        IReadOnlyList<string> GetPortNames();
        ISerialConnection? TryOpen(string portName); // 9600 baud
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
        private bool _isWarningVisible = true;

        private ISerialConnection? _currentConnection;     // active connection (connected or detection)
        private PacketAssembler? _currentAssembler;
        private Action<byte[]>? _assemblerHandler;         // handler for current assembler

        /* detection state */
        private List<string> _detectPorts = new();
        private int _detectIndex;
        private string? _detectCurrentPort;
        private TimeSpan? _detectConnectionStart;          // start time of current port detection
        private ISerialConnection? _detectConnection;      // port being tested
        private PacketAssembler? _detectAssembler;         // assembler for detection

        /* retry state */
        private TimeSpan? _backoffStart;                  // start time of current backoff
        private TimeSpan _backoffDuration;
        private int _failCount;                           // consecutive failures

        /* data reception state */
        private TimeSpan? _lastPacketTime;                // time of last received packet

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
            // Advance state machine based on current state
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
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

        public void Dispose()
        {
            DisposeCurrentConnection();
            _assemblerHandler = null;
            _currentAssembler = null;
            _detectAssembler = null;
            _detectConnection = null;
        }

        /* ----------------- State helpers ----------------- */

        private void StartDetection(TimeSpan now)
        {
            // Reset detection state
            _detectPorts = _provider.GetPortNames()
                                    .OrderBy(x => x, StringComparer.Ordinal)
                                    .ToList();
            _detectIndex = 0;
            _detectConnection = null;
            _detectConnectionStart = null;
            _detectCurrentPort = null;
            _detectAssembler = new PacketAssembler();
            _assemblerHandler = data => OnDetectionPacket(data, now);
            _detectAssembler.PacketReceived += _assemblerHandler;
            _state = ConnectionState.Detecting;
            _isWarningVisible = true;
        }

        private void HandleDetecting(TimeSpan now)
        {
            // If no ports to try, fail detection
            if (_detectPorts.Count == 0)
            {
                TransitionToWaiting(now);
                return;
            }

            // Ensure detection connection and assembler exist
            if (_detectConnection == null)
            {
                // Try next port
                while (_detectIndex < _detectPorts.Count)
                {
                    string port = _detectPorts[_detectIndex];
                    var conn = _provider.TryOpen(port);
                    if (conn == null)
                    {
                        _detectIndex++;
                        continue; // try next port
                    }

                    // Open succeeded
                    _detectConnection = conn;
                    _detectCurrentPort = port;
                    _detectConnectionStart = now;
                    // attach handler to detect packets
                    _detectAssembler?.Dispose();
                    _detectAssembler = new PacketAssembler();
                    _assemblerHandler = data => OnDetectionPacket(data, now);
                    _detectAssembler.PacketReceived += _assemblerHandler;
                    break;
                }

                // If no port opened
                if (_detectConnection == null)
                {
                    TransitionToWaiting(now);
                    return;
                }
            }

            // Read and feed data for current port
            try
            {
                var bytes = _detectConnection.ReadAvailable();
                if (bytes.Length > 0)
                    _detectAssembler?.Feed(bytes);
            }
            catch (IOException)
            {
                // Port removed while detecting
                DisposeDetectionConnection();
                _detectIndex++;
                // Continue loop to try next port
                HandleDetecting(now);
                return;
            }

            // Check if packet already received (handled by OnDetectionPacket)
            if (_state == ConnectionState.Connected)
                return;

            // Check if detection window expired
            if (_detectConnectionStart.HasValue &&
                now >= _detectConnectionStart.Value + _options.DetectWindow)
            {
                // No packet within window, fail this port
                DisposeDetectionConnection();
                _detectIndex++;
                // Continue to next port or fail overall
                HandleDetecting(now);
                return;
            }

            // Still waiting for packet on current port
            // Do nothing else; stay in Detecting state
        }

        private void HandleConnected(TimeSpan now)
        {
            // Read available data
            try
            {
                var bytes = _currentConnection!.ReadAvailable();
                if (bytes.Length > 0)
                    _currentAssembler?.Feed(bytes);
            }
            catch (IOException)
            {
                // Device removed while connected
                DisposeCurrentConnection();
                TransitionToWaiting(now);
                return;
            }

            // Update warning state
            if (_lastPacketTime.HasValue && now - _lastPacketTime.Value <= _options.SilenceTimeout)
                _isWarningVisible = false;
            else
                _isWarningVisible = true;
        }

        private void HandleWaiting(TimeSpan now)
        {
            // Warning always visible when waiting
            _isWarningVisible = true;

            if (_backoffStart.HasValue && now >= _backoffStart.Value + _backoffDuration)
            {
                // Start detection again
                StartDetection(now);
            }
        }

        /* ----------------- Packet handling ----------------- */

        private void OnDetectionPacket(byte[] packet, TimeSpan now)
        {
            // Successful detection
            _state = ConnectionState.Connected;
            _connectedPort = _detectCurrentPort;
            _lastPacketTime = now;
            _isWarningVisible = false;

            // Clean up detection specific objects
            DisposeDetectionConnection();

            // Prepare for normal operation
            _currentConnection = _detectConnection;
            _detectConnection = null;
            _detectConnectionStart = null;
            _detectCurrentPort = null;
            _detectAssembler = null;
            _assemblerHandler = null;

            // Attach handler for forwarding packets
            _currentAssembler = new PacketAssembler();
            _currentAssembler.PacketReceived += p => {
                _lastPacketTime = now; // use current tick time
                _isWarningVisible = false;
                PacketReceived?.Invoke(p);
            };

            // Feed the detected packet immediately
            _currentAssembler.Feed(packet);

            // Reset failure counters
            _failCount = 0;
            _backoffDuration = _options.InitialBackoff;
            _backoffStart = null;
        }

        /* ----------------- Transition helpers ----------------- */

        private void TransitionToWaiting(TimeSpan now)
        {
            DisposeDetectionConnection();
            DisposeCurrentConnection();

            _state = ConnectionState.WaitingToRetry;
            _connectedPort = null;
            _isWarningVisible = true;
            _lastPacketTime = null;

            // Increment failure counter and compute backoff
            _failCount++;
            _backoffDuration = TimeSpan.FromTicks(
                Math.Min(_options.InitialBackoff.Ticks << (_failCount - 1), _options.MaxBackoff.Ticks));
            _backoffStart = now;
        }

        /* ----------------- Resource cleanup ----------------- */

        private void DisposeCurrentConnection()
        {
            if (_currentConnection != null)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
            }
            if (_currentAssembler != null)
            {
                _currentAssembler.PacketReceived -= null;
                _currentAssembler = null;
            }
        }

        private void DisposeDetectionConnection()
        {
            if (_detectConnection != null)
            {
                _detectConnection.Dispose();
                _detectConnection = null;
            }
            if (_detectAssembler != null)
            {
                _detectAssembler.PacketReceived -= _assemblerHandler;
                _detectAssembler = null;
            }
            _assemblerHandler = null;
        }
    }
}
