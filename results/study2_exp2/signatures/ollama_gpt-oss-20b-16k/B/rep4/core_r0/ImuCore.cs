using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core
{
    public sealed class ConnectionManager : IDisposable
    {
        private readonly ISerialPortProvider _provider;
        private readonly ConnectionOptions _options;

        private ConnectionState _state = ConnectionState.NotStarted;
        private string? _connectedPort;
        private ISerialConnection? _currentConnection;
        private PacketAssembler? _assembler;
        private TimeSpan? _detectionStartTime;
        private TimeSpan? _lastPacketTime;
        private TimeSpan _waitingStartTime;
        private TimeSpan _waitDuration;
        private TimeSpan _currentBackoff;
        private IReadOnlyList<string> _portNames = Array.Empty<string>();
        private int _detectionPortIndex;

        public event Action<byte[]>? PacketReceived;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _options = options ?? new ConnectionOptions();
            _currentBackoff = _options.InitialBackoff;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;
        public bool IsWarningVisible => _state != ConnectionState.Connected;

        public void Tick(TimeSpan now)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    StartDetection(now);
                    // fall through

                case ConnectionState.Detecting:
                    if (_currentConnection == null)
                    {
                        if (!TryOpenNextPort(now))
                        {
                            TransitionToWaiting(now);
                        }
                    }

                    if (_currentConnection != null)
                    {
                        ReadAndFeed(now);
                        if (_detectionStartTime.HasValue &&
                            now - _detectionStartTime.Value > _options.DetectWindow)
                        {
                            CloseCurrentConnection();
                            if (!TryOpenNextPort(now))
                            {
                                TransitionToWaiting(now);
                            }
                        }
                    }
                    break;

                case ConnectionState.Connected:
                    if (_currentConnection != null)
                    {
                        ReadAndFeed(now);
                        if (_lastPacketTime.HasValue &&
                            now - _lastPacketTime.Value > _options.SilenceTimeout)
                        {
                            // No packet received within silence timeout
                            TransitionToWaiting(now);
                        }
                    }
                    else
                    {
                        // Should not happen, but recover
                        TransitionToWaiting(now);
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now - _waitingStartTime >= _waitDuration)
                    {
                        _state = ConnectionState.Detecting;
                        StartDetection(now);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CloseCurrentConnection();
            PacketReceived = null;
        }

        #region Private helpers

        private bool _disposed;

        private void StartDetection(TimeSpan now)
        {
            _portNames = _provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            _detectionPortIndex = 0;
            _currentConnection = null;
            _assembler = null;
            _detectionStartTime = null;
            _lastPacketTime = null;
            _connectedPort = null;
        }

        private bool TryOpenNextPort(TimeSpan now)
        {
            while (_detectionPortIndex < _portNames.Count)
            {
                string port = _portNames[_detectionPortIndex++];
                ISerialConnection? conn = _provider.TryOpen(port);
                if (conn != null)
                {
                    _currentConnection = conn;
                    _connectedPort = port;
                    _assembler = new PacketAssembler();
                    _assembler.PacketReceived += OnPacketReceived;
                    _detectionStartTime = now;
                    return true;
                }
            }
            return false;
        }

        private void ReadAndFeed(TimeSpan now)
        {
            if (_currentConnection == null) return;
            try
            {
                byte[] data = _currentConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler?.Feed(data);
                }
            }
            catch (IOException)
            {
                // Device removed
                TransitionToWaiting(now);
            }
        }

        private void OnPacketReceived(byte[] packet)
        {
            if (_state == ConnectionState.Detecting && _detectionStartTime.HasValue)
            {
                // 'now' is the last tick time
                if (_currentTick.HasValue &&
                    _currentTick.Value - _detectionStartTime.Value <= _options.DetectWindow)
                {
                    TransitionToConnected(_connectedPort!, _currentTick.Value, packet);
                }
                // else ignore packet
            }
            else if (_state == ConnectionState.Connected)
            {
                _lastPacketTime = _currentTick;
                PacketReceived?.Invoke(packet);
            }
        }

        private TimeSpan? _currentTick;

        // We capture the current tick time for event handling
        private void UpdateCurrentTick(TimeSpan now)
        {
            _currentTick = now;
        }

        // We need to override Tick to set current tick before processing
        public void Tick(TimeSpan now)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));
            UpdateCurrentTick(now);

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    _state = ConnectionState.Detecting;
                    StartDetection(now);
                    // fall through

                case ConnectionState.Detecting:
                    if (_currentConnection == null)
                    {
                        if (!TryOpenNextPort(now))
                        {
                            TransitionToWaiting(now);
                        }
                    }

                    if (_currentConnection != null)
                    {
                        ReadAndFeed(now);
                        if (_detectionStartTime.HasValue &&
                            now - _detectionStartTime.Value > _options.DetectWindow)
                        {
                            CloseCurrentConnection();
                            if (!TryOpenNextPort(now))
                            {
                                TransitionToWaiting(now);
                            }
                        }
                    }
                    break;

                case ConnectionState.Connected:
                    if (_currentConnection != null)
                    {
                        ReadAndFeed(now);
                        if (_lastPacketTime.HasValue &&
                            now - _lastPacketTime.Value > _options.SilenceTimeout)
                        {
                            TransitionToWaiting(now);
                        }
                    }
                    else
                    {
                        TransitionToWaiting(now);
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now - _waitingStartTime >= _waitDuration)
                    {
                        _state = ConnectionState.Detecting;
                        StartDetection(now);
                    }
                    break;
            }
        }

        private void TransitionToConnected(string portName, TimeSpan now, byte[] packet)
        {
            _state = ConnectionState.Connected;
            _connectedPort = portName;
            _lastPacketTime = now;
            _detectionStartTime = null;
            _waitDuration = TimeSpan.Zero; // not used in Connected
            _currentBackoff = _options.InitialBackoff; // reset backoff
            PacketReceived?.Invoke(packet);
        }

        private void TransitionToWaiting(TimeSpan now)
        {
            CloseCurrentConnection();
            _state = ConnectionState.WaitingToRetry;
            _waitingStartTime = now;
            _waitDuration = _currentBackoff;
            _currentBackoff = TimeSpan.Min(_currentBackoff * 2, _options.MaxBackoff);
            _connectedPort = null;
            _lastPacketTime = null;
        }

        private void CloseCurrentConnection()
        {
            if (_currentConnection != null)
            {
                _assembler?.PacketReceived -= OnPacketReceived;
                _assembler = null;
                _currentConnection.Dispose();
                _currentConnection = null;
            }
        }

        #endregion
    }
}
