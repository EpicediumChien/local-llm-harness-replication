using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    // State
    private ConnectionState _state;
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    // Internal connection & assembler
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private bool _packetReceivedInDetection;
    private bool _waitForWindow;
    private TimeSpan _windowStart;

    // Connected packet flag
    private bool _packetReceivedInConnected;

    // Detection bookkeeping
    private string[]? _portsList;
    private int _attemptIndex;

    // Backoff bookkeeping
    private TimeSpan _backoffStart;
    private TimeSpan _backoffDuration;   // current backoff to use
    private TimeSpan _nextBackoff;       // next backoff after failure

    // Last packet timestamp
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();

        _state = ConnectionState.NotStarted;
        _backoffDuration = _options.InitialBackoff;
        _nextBackoff = _options.InitialBackoff;
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // Start detection immediately
                _state = ConnectionState.Detecting;
                // fall through
                goto case ConnectionState.Detecting;
            case ConnectionState.Detecting:
                ProcessDetecting(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                ProcessWaitingToRetry(now);
                break;
        }
    }

    private void ProcessDetecting(TimeSpan now)
    {
        // Initialize ports list if first time
        if (_portsList == null)
        {
            _portsList = _provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            _attemptIndex = 0;
        }

        // If we already waiting for window to finish
        if (_waitForWindow)
        {
            if (now - _windowStart >= _options.DetectWindow)
            {
                // Connection succeeded after waiting
                Connect(_connection, _portsList[_attemptIndex], now);
                _waitForWindow = false;
            }
            return;
        }

        // Open next port if needed
        if (_connection == null)
        {
            if (_attemptIndex >= _portsList.Length)
            {
                // No more ports: failure
                FailDetection(now);
                return;
            }

            string port = _portsList[_attemptIndex];
            _connection = _provider.TryOpen(port);
            if (_connection == null)
            {
                _attemptIndex++;
                // Try next port immediately in same tick
                ProcessDetecting(now);
                return;
            }

            // Reset detection flags
            _packetReceivedInDetection = false;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnDetectionPacketReceived;
        }

        // Read available data
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            // Read error: discard port and try next
            DisposeCurrent();
            _attemptIndex++;
            ProcessDetecting(now);
            return;
        }

        // Check if we received a packet
        if (_packetReceivedInDetection)
        {
            // If this is the last port, connect immediately
            if (_attemptIndex == _portsList.Length - 1)
            {
                Connect(_connection, _portsList[_attemptIndex], now);
                _packetReceivedInDetection = false;
            }
            else
            {
                // Start waiting for the detection window
                _waitForWindow = true;
                _windowStart = now;
            }
            return;
        }

        // No packet yet, keep the connection open and wait for next Tick
    }

    private void ProcessConnected(TimeSpan now)
    {
        _packetReceivedInConnected = false;

        try
        {
            byte[] data = _connection?.ReadAvailable() ?? Array.Empty<byte>();
            if (data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            // Connection lost
            LoseConnection(now);
            return;
        }

        if (_packetReceivedInConnected)
        {
            _lastPacketTime = now;
        }

        // Check silence timeout
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            LoseConnection(now);
        }
    }

    private void ProcessWaitingToRetry(TimeSpan now)
    {
        if (now - _backoffStart >= _backoffDuration)
        {
            // Start detection again
            _state = ConnectionState.Detecting;
            _portsList = null; // reset ports list
            _attemptIndex = 0;
            // backoffDuration remains as is; nextBackoff will be used after next failure
        }
    }

    private void FailDetection(TimeSpan now)
    {
        // All ports exhausted without success
        DisposeCurrent();

        // Prepare backoff for next attempt
        _backoffStart = now;
        _backoffDuration = _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _state = ConnectionState.WaitingToRetry;
    }

    private void LoseConnection(TimeSpan now)
    {
        DisposeCurrent();

        // Prepare backoff for reconnection
        _backoffStart = now;
        _backoffDuration = _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _state = ConnectionState.WaitingToRetry;
    }

    private void Connect(ISerialConnection conn, string port, TimeSpan now)
    {
        // Clean up detection resources
        DisposeCurrent();

        _connection = conn;
        _connectedPort = port;
        _lastPacketTime = now;
        _state = ConnectionState.Connected;

        // Set up assembler for live packets
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnConnectedPacketReceived;
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        _packetReceivedInDetection = true;
    }

    private void OnConnectedPacketReceived(byte[] packet)
    {
        _packetReceivedInConnected = true;
        PacketReceived?.Invoke(packet);
    }

    private void DisposeCurrent()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnDetectionPacketReceived;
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
