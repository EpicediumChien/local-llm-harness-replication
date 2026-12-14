using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Manages detection, connection, reconnection and warning logic for an IMU device.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;
    private string[] _ports = Array.Empty<string>();
    private int _portIndex = 0;

    private TimeSpan _backoff;
    private TimeSpan _nextRetryTime;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _currentAssembler;

    private TimeSpan _detectionStartTime;
    private TimeSpan _lastPacketTime;

    private bool _packetReceivedDuringDetection;
    private byte[]? _detectedPacket;

    private readonly Action<byte[]> _detectHandler;
    private readonly Action<byte[]> _connectedHandler;
    private TimeSpan _tickNow;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;

        _detectHandler = packet =>
        {
            _packetReceivedDuringDetection = true;
            _detectedPacket = packet;
        };

        _connectedHandler = packet =>
        {
            _lastPacketTime = _tickNow;
            PacketReceived?.Invoke(packet);
        };
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _isWarningVisible;

    public void Tick(TimeSpan now)
    {
        _tickNow = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                // fall through

            case ConnectionState.Detecting:
                DetectLoop(now);
                break;

            case ConnectionState.Connected:
                ConnectedLoop(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    // backoff already set; portIndex reset below
                }
                break;
        }

        UpdateWarning(now);
    }

    private void DetectLoop(TimeSpan now)
    {
        if (_ports.Length == 0)
        {
            // Initial port enumeration
            _ports = _provider.GetPortNames()
                               .OrderBy(p => p, StringComparer.Ordinal)
                               .ToArray();
            _portIndex = 0;
        }

        while (true)
        {
            if (_portIndex >= _ports.Length)
            {
                // All ports tried – backoff and wait
                SetWaiting(now);
                return;
            }

            var port = _ports[_portIndex];

            if (_currentConnection == null)
            {
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // Open failed – try next port immediately
                    _portIndex++;
                    continue;
                }

                _currentConnection = conn;
                _currentAssembler = new PacketAssembler();
                _currentAssembler.PacketReceived += _detectHandler;
                _detectionStartTime = now;
            }

            try
            {
                var data = _currentConnection.ReadAvailable();
                _currentAssembler?.Feed(data);
            }
            catch (IOException)
            {
                // Read error – skip to next port
                DisposeConnection();
                _portIndex++;
                continue;
            }

            if (_packetReceivedDuringDetection)
            {
                // IMU found – connect
                var packet = _detectedPacket!;
                _connectedPort = port;
                _state = ConnectionState.Connected;
                _lastPacketTime = now;

                // Switch to connected packet handler
                _currentAssembler!.PacketReceived -= _detectHandler;
                _currentAssembler.PacketReceived += _connectedHandler;

                // Reset detection flags
                _packetReceivedDuringDetection = false;
                _detectedPacket = null;

                // Reset backoff
                _backoff = _options.InitialBackoff;
                _portIndex = 0;

                // Emit packet
                PacketReceived?.Invoke(packet);

                return;
            }

            if (now - _detectionStartTime >= _options.DetectWindow)
            {
                // Detection window expired – move to next port
                DisposeConnection();
                _portIndex++;
                continue;
            }

            // Still waiting for a packet
            break;
        }
    }

    private void ConnectedLoop(TimeSpan now)
    {
        try
        {
            var data = _currentConnection!.ReadAvailable();
            _currentAssembler!.Feed(data);
        }
        catch (IOException)
        {
            // Lost connection – transition to waiting
            DisposeConnection();
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _backoff;
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
            _portIndex = 0;
            _connectedPort = null;
            return;
        }
    }

    private void SetWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        DisposeConnection();
        _portIndex = 0;
    }

    private void UpdateWarning(TimeSpan now)
    {
        if (_state == ConnectionState.Connected)
        {
            _isWarningVisible = now - _lastPacketTime >= _options.SilenceTimeout;
        }
        else
        {
            _isWarningVisible = true;
        }
    }

    private void DisposeConnection()
    {
        if (_currentConnection != null)
        {
            _currentAssembler?.PacketReceived -= _detectHandler;
            _currentAssembler?.PacketReceived -= _connectedHandler;
            _currentConnection.Dispose();
            _currentConnection = null;
            _currentAssembler = null;
        }
        _connectedPort = null;
    }

    public void Dispose()
    {
        DisposeConnection();
        _state = ConnectionState.NotStarted;
    }
}
