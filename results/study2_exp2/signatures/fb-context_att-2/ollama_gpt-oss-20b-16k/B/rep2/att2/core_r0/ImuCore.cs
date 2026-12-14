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

        private ConnectionState _state = ConnectionState.NotStarted;
        private string? _connectedPort;
        private bool _isWarningVisible = true;

        private ISerialConnection? _currentConnection;
        private PacketAssembler? _assembler;
        private TimeSpan _detectionStart; // zero when not detecting
        private TimeSpan _retryStart;
        private TimeSpan _currentBackoff; // zero until first failure
        private TimeSpan _lastPacketTime;

        private List<string> _sortedPorts = new();
        private int _portIndex;

        private byte[]? _lastDetectedPacket;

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
            // Initial transition from NotStarted to Detecting
            if (_state == ConnectionState.NotStarted)
            {
                TransitionToDetecting(now);
            }

            switch (_state)
            {
                case ConnectionState.Detecting:
                    ProcessDetecting(now);
                    break;
                case ConnectionState.Connected:
                    ProcessConnected(now);
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now - _retryStart >= _currentBackoff)
                    {
                        TransitionToDetecting(now);
                    }
                    break;
            }

            // Update warning visibility
            _isWarningVisible = _state != ConnectionState.Connected;
        }

        public void Dispose()
        {
            CloseCurrentConnection();
            _state = ConnectionState.NotStarted;
            _connectedPort = null;
            _isWarningVisible = true;
        }

        private void TransitionToDetecting(TimeSpan now)
        {
            CloseCurrentConnection();
            _state = ConnectionState.Detecting;
            _sortedPorts = _provider.GetPortNames().OrderBy(p => p).ToList();
            _portIndex = 0;
            _detectionStart = TimeSpan.Zero;
            _currentBackoff = TimeSpan.Zero;
            _retryStart = default;
            _lastDetectedPacket = null;
        }

        private void ProcessDetecting(TimeSpan now)
        {
            while (true)
            {
                if (_currentConnection == null)
                {
                    if (!TryOpenNextPort(now, out bool gotPacket))
                    {
                        // No ports left to try
                        TransitionToWaitingToRetry(now);
                        break;
                    }
                    if (gotPacket)
                    {
                        TransitionToConnected(now);
                        break;
                    }
                    // Port opened but no packet yet; will read in next iteration
                }

                if (!ProcessReadFromCurrent(now, out bool packetReceived))
                {
                    // IOException handled in ProcessReadFromCurrent, try next port
                    continue;
                }

                if (packetReceived)
                {
                    TransitionToConnected(now);
                    break;
                }

                if (now - _detectionStart >= _options.DetectWindow)
                {
                    // Detection window expired
                    CloseCurrentConnection();
                    continue; // try next port
                }

                // No packet yet and window not expired
                break;
            }
        }

        private bool TryOpenNextPort(TimeSpan now, out bool gotPacket)
        {
            gotPacket = false;
            while (_portIndex < _sortedPorts.Count)
            {
                string port = _sortedPorts[_portIndex++];
                ISerialConnection? conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    continue; // try next
                }

                _currentConnection = conn;
                _connectedPort = port;
                _assembler = new PacketAssembler();
                _detectionStart = now;
                try
                {
                    var data = conn.ReadAvailable();
                    if (data.Length > 0)
                    {
                        bool packetRec = false;
                        Action<byte[]> handler = pkt =>
                        {
                            packetRec = true;
                            _lastDetectedPacket = pkt;
                        };
                        _assembler.PacketReceived += handler;
                        _assembler.Feed(data);
                        _assembler.PacketReceived -= handler;
                        gotPacket = packetRec;
                    }
                }
                catch (IOException)
                {
                    CloseCurrentConnection();
                    continue; // try next
                }
                return true;
            }
            return false;
        }

        private bool ProcessReadFromCurrent(TimeSpan now, out bool packetReceived)
        {
            packetReceived = false;
            try
            {
                var data = _currentConnection!.ReadAvailable();
                if (data.Length > 0)
                {
                    bool pktRec = false;
                    Action<byte[]> handler = pkt =>
                    {
                        pktRec = true;
                        PacketReceived?.Invoke(pkt);
                    };
                    _assembler!.PacketReceived += handler;
                    _assembler.Feed(data);
                    _assembler.PacketReceived -= handler;
                    packetReceived = pktRec;
                }
            }
            catch (IOException)
            {
                CloseCurrentConnection();
                return false;
            }
            return true;
        }

        private void ProcessConnected(TimeSpan now)
        {
            bool packetReceived = false;
            try
            {
                var data = _currentConnection!.ReadAvailable();
                if (data.Length > 0)
                {
                    bool pktRec = false;
                    Action<byte[]> handler = pkt =>
                    {
                        pktRec = true;
                        PacketReceived?.Invoke(pkt);
                    };
                    _assembler!.PacketReceived += handler;
                    _assembler.Feed(data);
                    _assembler.PacketReceived -= handler;
                    packetReceived = pktRec;
                }
            }
            catch (IOException)
            {
                TransitionToWaitingToRetry(now);
                return;
            }

            if (packetReceived)
            {
                _lastPacketTime = now;
            }
            else if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                TransitionToWaitingToRetry(now);
            }
        }

        private void TransitionToConnected(TimeSpan now)
        {
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            _currentBackoff = TimeSpan.Zero;

            // Fire packet received if it was detected during detection
            if (_lastDetectedPacket != null)
            {
                PacketReceived?.Invoke(_lastDetectedPacket);
                _lastDetectedPacket = null;
            }
        }

        private void TransitionToWaitingToRetry(TimeSpan now)
        {
            CloseCurrentConnection();
            _state = ConnectionState.WaitingToRetry;
            _retryStart = now;

            if (_currentBackoff == TimeSpan.Zero)
            {
                _currentBackoff = _options.InitialBackoff;
            }
            else
            {
                long newTicks = _currentBackoff.Ticks * 2;
                if (newTicks > _options.MaxBackoff.Ticks)
                    newTicks = _options.MaxBackoff.Ticks;
                _currentBackoff = TimeSpan.FromTicks(newTicks);
            }
        }

        private void CloseCurrentConnection()
        {
            _currentConnection?.Dispose();
            _currentConnection = null;
            _connectedPort = null;
            _assembler = null;
            _detectionStart = TimeSpan.Zero;
        }
    }
}
