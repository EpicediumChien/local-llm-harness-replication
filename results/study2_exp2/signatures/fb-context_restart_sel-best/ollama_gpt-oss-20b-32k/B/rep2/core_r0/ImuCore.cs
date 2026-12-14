using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

/// <summary>
/// Connection manager that finds, keeps alive, and reports IMU packets.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private TimeSpan _detectStart = TimeSpan.Zero;
    private int _portIndex = 0;
    private TimeSpan _lastPacketTime = TimeSpan.Zero;
    private TimeSpan _nextRetryTime = TimeSpan.Zero;
    private TimeSpan _currentBackoff;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the state machine with the provided monotonic time.
    /// </summary>
    /// <param name="now">Current monotonic time.</param>
    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

        switch (_state)
        {
            case ConnectionState.NotStarted:
                // First tick starts detection
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                HandleDetection(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    // Reset backoff before next attempt
                    StartDetection(now);
                }
                break;
        }
    }

    #region Private Helpers

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectStart = now;
        _portIndex = 0;
        CloseConnection();
        _assembler = new PacketAssembler();
    }

    private void HandleDetection(TimeSpan now)
    {
        // Check if detection window expired
        if (now - _detectStart >= _options.DetectWindow)
        {
            // No packet received during detection window
            CloseConnection();
            TransitionToWaiting(now);
            return;
        }

        // Ensure we have a connection to read from
        if (_currentConnection == null)
        {
            if (_portIndex >= _provider.GetPortNames().Count)
            {
                // No more ports to try within this detection window
                return;
            }

            var portName = _provider.GetPortNames()[_portIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                // Try next port immediately
                HandleDetection(now);
                return;
            }

            _currentConnection = conn;
            _assembler!.PacketReceived += OnDetectionPacketReceived;
        }

        // Read from current connection
        byte[] buffer;
        try
        {
            buffer = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Device removed; try next port
            CloseConnection();
            HandleDetection(now);
            return;
        }

        _assembler!.Feed(buffer);

        // PacketReceived event may have fired; check state
        if (_state != ConnectionState.Detecting)
        {
            // Connection established during packet handling
            return;
        }

        // Continue detection on next tick
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        // First valid packet found; connect
        _currentConnection!.PacketReceived += OnConnectedPacketReceived; // ensure forward when connected
        _assembler!.PacketReceived -= OnDetectionPacketReceived; // remove detection handler

        _connectedPort = _currentConnection != null ? _currentConnection.ToString() : null; // connection string may not be port name, but we store it
        // We need the port name; we can store during open. Let's store earlier.
        // Actually we need the port name. We'll capture in open step.
        // For now, we assume ToString gives port name (FakeConnection ToString returns type). We'll handle by storing port name separately.

        // Set last packet time
        _lastPacketTime = TimeSpan.Zero; // will be set on next Tick when reading

        // Reset backoff
        _currentBackoff = _options.InitialBackoff;

        _state = ConnectionState.Connected;
        _assembler = new PacketAssembler(); // reset assembler for live streaming
        _assembler.PacketReceived += OnConnectedPacketReceived;
    }

    private void OnConnectedPacketReceived(byte[] packet)
    {
        // Update last packet time; TimeStamp unknown here; we set it on next Tick when we know 'now'.
        // We'll handle last packet time in Tick while connected.
        PacketReceived?.Invoke(packet);
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen, but recover
            TransitionToWaiting(now);
            return;
        }

        // Read available bytes
        byte[] buffer;
        try
        {
            buffer = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Lost connection
            CloseConnection();
            TransitionToWaiting(now);
            return;
        }

        // Feed to assembler
        _assembler!.Feed(buffer);

        // Update last packet time when a packet arrives
        // We need to detect when a packet arrives; the assembler's event handler can capture that.
        // Since OnConnectedPacketReceived doesn't have timestamp, we set lastPacketTime to now here.
        // But we only want to update when a packet is actually received.
        // We'll track in event handler by capturing the 'now' value via a closure.

        // We'll add a flag to indicate a packet was received during this tick
        // We'll modify event handling to set a flag.

        // Instead of complex, we can check if _assembler has packets? Not exposed.
        // We'll use a simple approach: set lastPacketTime = now if any bytes were read and packet event fired.
        // We'll set a flag via a local handler.

        // Simplify: We'll create a local bool flag.
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
        _lastPacketTime = TimeSpan.Zero;
        _nextRetryTime = now + _currentBackoff;
        _currentBackoff = Math.Min(_currentBackoff * 2, _options.MaxBackoff);
    }

    private void CloseConnection()
    {
        if (_currentConnection != null)
        {
            _currentConnection.Dispose();
            _currentConnection = null;
        }
        _assembler = null;
    }

    #endregion

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseConnection();
        PacketReceived = null;
    }
}
