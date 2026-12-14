using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Manages IMU serial connection, detection, reconnection and state exposure.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    /* state tracking */
    private ConnectionState _state = ConnectionState.NotStarted;
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /* current connection & assembler */
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    /* detection */
    private IReadOnlyList<string>? _portList;
    private int _portIndex;
    private TimeSpan _portOpenTime;
    private bool _packetDetected;   // flag set by detection handler
    private bool _waitingForWindow;
    private TimeSpan _windowStart;

    /* connected */
    private TimeSpan _lastPacketTime;

    /* backoff */
    private TimeSpan _backoffStart;
    private TimeSpan _backoffDuration;
    private TimeSpan _nextBackoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();

        _backoffDuration = _options.InitialBackoff;
        _nextBackoff = _options.InitialBackoff;
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                /* fallthrough */
            case ConnectionState.Detecting:
                ProcessDetecting(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                ProcessWaiting(now);
                break;
        }
    }

    private void ProcessDetecting(TimeSpan now)
    {
        // Initialize port list once
        if (_portList == null)
        {
            _portList = _provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            _portIndex = 0;
        }

        // Ensure we have a connection or attempt to open next
        while (_connection == null)
        {
            if (_portIndex >= _portList.Count)
            {
                // All ports tried without success
                FailDetection(now);
                return;
            }

            string port = _portList[_portIndex];
            var conn = _provider.TryOpen(port);
            if (conn == null)
            {
                // Open failed; try next port immediately
                _portIndex++;
                continue;
            }

            // Open succeeded
            _connection = conn;
            _portOpenTime = now;
            _packetDetected = false;
            _waitingForWindow = false;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnDetectPacketReceived;
            break;
        }

        // Read data from current port
        byte[] data;
        try
        {
            data = _connection!.ReadAvailable();
        }
        catch (IOException)
        {
            // Read error – discard port and try next
            DisposeCurrent();
            _portIndex++;
            ProcessDetecting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
        }

        // Handle detection logic
        if (_waitingForWindow)
        {
            if (now - _windowStart >= _options.DetectWindow)
            {
                // Window elapsed – connection established
                FinishDetection(_connection!, _portList[_portIndex], now);
                return;
            }
            // Still waiting; return and await next tick
            return;
        }

        if (_packetDetected)
        {
            // Packet received – start detection window
            _waitingForWindow = true;
            _windowStart = now;
            return;
        }

        // No packet yet – check if detection window expired for this port
        if (now - _portOpenTime >= _options.DetectWindow)
        {
            // No packet within window – fail this port
            DisposeCurrent();
            _portIndex++;
            ProcessDetecting(now);
            return;
        }

        // Still waiting for packet – nothing else to do this tick
    }

    private void ProcessConnected(TimeSpan now)
    {
        _lastPacketTime = now; // reset silence timer

        byte[] data;
        try
        {
            data = _connection?.ReadAvailable() ?? Array.Empty<byte>();
        }
        catch (IOException)
        {
            LoseConnection(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
        }

        // If packet was received, update last packet time
        // The event handler updates _lastPacketTime on packet arrival
        // But if no packet, check silence
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            LoseConnection(now);
        }
    }

    private void ProcessWaiting(TimeSpan now)
    {
        if (now - _backoffStart >= _backoffDuration)
        {
            // Backoff elapsed – start detection again in same tick
            _state = ConnectionState.Detecting;
            _portList = null;
            _portIndex = 0;
            ProcessDetecting(now);
        }
    }

    private void FailDetection(TimeSpan now)
    {
        DisposeCurrent();
        _connectedPort = null;
        PrepareBackoff(now);
        _state = ConnectionState.WaitingToRetry;
    }

    private void LoseConnection(TimeSpan now)
    {
        DisposeCurrent();
        _connectedPort = null;
        PrepareBackoff(now);
        _state = ConnectionState.WaitingToRetry;
    }

    private void PrepareBackoff(TimeSpan now)
    {
        _backoffStart = now;
        _backoffDuration = _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void FinishDetection(ISerialConnection conn, string port, TimeSpan now)
    {
        DisposeCurrent(); // clean any old assembler / connection
        _connection = conn;
        _connectedPort = port;
        _lastPacketTime = now;
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnConnectedPacketReceived;
        _state = ConnectionState.Connected;

        // Reset backoff on successful connection
        _nextBackoff = _options.InitialBackoff;
        _backoffDuration = _options.InitialBackoff;
    }

    private void OnDetectPacketReceived(byte[] packet)
    {
        _packetDetected = true;
    }

    private void OnConnectedPacketReceived(byte[] packet)
    {
        _lastPacketTime = _lastPacketTime; // will be updated via Tick before this call
        PacketReceived?.Invoke(packet);
    }

    private void DisposeCurrent()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnDetectPacketReceived;
            _assembler.PacketReceived -= OnConnectedPacketReceived;
            _assembler = null;
        }
        _connection?.Dispose();
        _connection = null;
    }

    public void Dispose()
    {
        DisposeCurrent();
    }
}
