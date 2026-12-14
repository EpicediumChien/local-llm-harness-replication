using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core
{
    public interface ISerialConnection : IDisposable
    {
        byte[] ReadAvailable(); // Throws IOException if the device has been removed
    }

    public interface ISerialPortProvider
    {
        IReadOnlyList<string> GetPortNames();
        ISerialConnection? TryOpen(string portName); // Opens at 9600 baud; null if cannot open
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

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _isWarningVisible;
        public event Action<byte[]>? PacketReceived;

        /* Connected session */
        private ISerialConnection? _currentConnection;
        private PacketAssembler? _currentAssembler;
        private Action<byte[]>? _connectedHandler;

        /* Detection session */
        private List<string> _detectPorts = new();
        private int _detectIndex;
        private ISerialConnection? _detectConnection;
        private PacketAssembler? _detectAssembler;
        private Action<byte[]>? _detectHandler;
        private string? _detectCurrentPort;
        private TimeSpan? _detectStart;

        /* Retry logic */
        private TimeSpan? _backoffStart;
        private TimeSpan _backoffDuration;
        private int _failCount;

        /* Timing */
        private TimeSpan? _lastPacketTime;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
        }

        public void Tick(TimeSpan now)
        {
            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    HandleDetecting(now);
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
            DisposeCurrent();
            DisposeDetection();
            _connectedHandler = null;
            _detectHandler = null;
        }

        /* State handlers */

        private void StartDetection(TimeSpan now)
        {
            _detectPorts = _provider.GetPortNames()
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToList();
            _detectIndex = 0;
            _detectConnection = null;
            _detectCurrentPort = null;
            _detectStart = null;
            _detectAssembler = null;
            _detectHandler = null;
            _state = ConnectionState.Detecting;
            _isWarningVisible = true;
        }

        private void HandleDetecting(TimeSpan now)
        {
            if (_state != ConnectionState.Detecting) return;

            // Open next port if not already opened
            if (_detectConnection == null)
            {
                while (_detectIndex < _detectPorts.Count)
                {
                    string port = _detectPorts[_detectIndex];
                    _detectIndex++;
                    var conn = _provider.TryOpen(port);
                    if (conn == null) continue;
                    _detectConnection = conn;
                    _detectCurrentPort = port;
                    _detectStart = now;
                    _detectAssembler = new PacketAssembler();
                    _detectHandler = p => OnDetectionPacket(p, now);
                    _detectAssembler.PacketReceived += _detectHandler;
                    break;
                }

                if (_detectConnection == null)
                {
                    // No ports left to try in this tick
                    if (_detectIndex < _detectPorts.Count)
                    {
                        HandleDetecting(now);
                    }
                    else
                    {
                        TransitionToWaiting(now);
                    }
                    return;
                }
            }

            // Read and feed data
            try
            {
                var data = _detectConnection.ReadAvailable();
                if (data.Length > 0)
                    _detectAssembler?.Feed(data);
            }
            catch (IOException)
            {
                // Port removed while detecting
                DisposeDetection();
                if (_detectIndex < _detectPorts.Count)
                {
                    HandleDetecting(now);
                }
                else
                {
                    TransitionToWaiting(now);
                }
                return;
            }

            // Check window expiry
            if (_detectStart.HasValue &&
                now >= _detectStart.Value + _options.DetectWindow)
            {
                DisposeDetection();
                if (_detectIndex < _detectPorts.Count)
                {
                    HandleDetecting(now);
                }
                else
                {
                    TransitionToWaiting(now);
                }
                return;
            }
        }

        private void HandleConnected(TimeSpan now)
        {
            if (_state != ConnectionState.Connected) return;

            // Read and feed data
            try
            {
                var data = _currentConnection!.ReadAvailable();
                if (data.Length > 0)
                    _currentAssembler?.Feed(data);
            }
            catch (IOException)
            {
                // Device removed
                DisposeCurrent();
                TransitionToWaiting(now);
                return;
            }

            // Update warning visibility
            if (_lastPacketTime.HasValue &&
                now - _lastPacketTime.Value <= _options.SilenceTimeout)
            {
                _isWarningVisible = false;
            }
            else
            {
                _isWarningVisible = true;
            }
        }

        private void HandleWaiting(TimeSpan now)
        {
            _isWarningVisible = true;

            if (_backoffStart.HasValue &&
                now >= _backoffStart.Value + _backoffDuration) // use >=
            {
                StartDetection(now);
                HandleDetecting(now); // process detection in the same tick
            }
        }

        /* Packet handling */

        private void OnDetectionPacket(byte[] packet, TimeSpan now)
        {
            // Transition to connected state
            _state = ConnectionState.Connected;
            _connectedPort = _detectCurrentPort;
            _lastPacketTime = now;
            _isWarningVisible = false;

            // Prepare connected connection and assembler
            _currentConnection = _detectConnection; // keep the same connection
            _currentAssembler = new PacketAssembler();
            _connectedHandler = p =>
            {
                _lastPacketTime = now;
                _isWarningVisible = false;
                PacketReceived?.Invoke(p);
            };
            _currentAssembler.PacketReceived += _connectedHandler;

            // Raise the detected packet immediately
            PacketReceived?.Invoke(packet);

            // Clean up detection resources
            DisposeDetection();

            // Reset backoff/failure counters
            _failCount = 0;
            _backoffDuration = _options.InitialBackoff;
            _backoffStart = null;
        }

        /* Transitions */

        private void TransitionToWaiting(TimeSpan now)
        {
            DisposeDetection();
            DisposeCurrent();

            _state = ConnectionState.WaitingToRetry;
            _connectedPort = null;
            _isWarningVisible = true;
            _lastPacketTime = null;

            // Increment failure counter and compute backoff
            _failCount++;
            long ticks = _options.InitialBackoff.Ticks << (_failCount - 1);
            ticks = Math.Min(ticks, _options.MaxBackoff.Ticks);
            _backoffDuration = TimeSpan.FromTicks(ticks);
            _backoffStart = now;
        }

        /* Resource cleanup */

        private void DisposeCurrent()
        {
            if (_currentConnection != null)
            {
                _currentConnection.Dispose();
                _currentConnection = null;
            }

            if (_currentAssembler != null)
            {
                if (_connectedHandler != null)
                    _currentAssembler.PacketReceived -= _connectedHandler;
                _currentAssembler = null;
            }

            _connectedHandler = null;
        }

        private void DisposeDetection()
        {
            if (_detectAssembler != null)
            {
                if (_detectHandler != null)
                    _detectAssembler.PacketReceived -= _detectHandler;
                _detectAssembler = null;
            }

            _detectHandler = null;
            _detectConnection?.Dispose();
            _detectConnection = null;
            _detectCurrentPort = null;
            _detectStart = null;
        }
    }
}
