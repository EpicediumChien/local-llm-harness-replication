using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection manager that automatically detects and maintains an IMU connection.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;

    // Current connection
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection state
    private string[]? _detectPorts;
    private int _detectIndex;
    private string? _detectPortName;
    private ISerialConnection? _detectConn;
    private PacketAssembler? _detectAsm;
    private TimeSpan _detectStart;

    // Backoff / waiting
    private TimeSpan _backoff;
    private TimeSpan _waitingUntil;

    // Time tracking
    private TimeSpan _currentTickTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetecting(now);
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
        DisposeDetectionResources();
        _connection?.Dispose();
        _connection = null;
        _assembler?.PacketReceived -= ForwardPacket;
        _assembler = null;
    }

    #region Detection

    private void StartDetecting(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectPorts = _provider.GetPortNames()
                                 .OrderBy(p => p, StringComparer.Ordinal)
                                 .ToArray();
        _detectIndex = 0;
        _detectPortName = null;
        _detectConn = null;
        _detectAsm = null;
    }

    private void HandleDetecting(TimeSpan now)
    {
        // Open next port if none currently open
        while (_detectConn == null && _detectIndex < _detectPorts!.Length)
        {
            string portName = _detectPorts[_detectIndex++];
            ISerialConnection? conn = null;
            try { conn = _provider.TryOpen(portName); } catch { /* ignore */ }

            if (conn == null)
                continue; // try next

            var asm = new PacketAssembler();
            asm.PacketReceived += OnDetectPacket;
            _detectAsm = asm;
            _detectConn = conn;
            _detectPortName = portName;
            _detectStart = now;

            try
            {
                byte[] data = conn.ReadAvailable();
                asm.Feed(data);
            }
            catch (IOException)
            {
                // Failed to read initially, close and continue
                conn.Dispose();
                _detectConn = null;
                _detectAsm = null;
                continue;
            }

            // If packet received, OnDetectPacket will connect and state changes to Connected.
            if (_state == ConnectionState.Connected)
                return;
        }

        // No port could be opened or all tried
        if (_detectConn == null)
        {
            TransitionToWaiting(now);
            return;
        }

        // Read new data from the current detection connection
        bool error = false;
        try
        {
            byte[] data = _detectConn.ReadAvailable();
            _detectAsm?.Feed(data);
        }
        catch (IOException)
        {
            error = true;
        }

        if (_state == ConnectionState.Connected)
            return; // connected during packet handling

        if (error)
        {
            _detectConn.Dispose();
            _detectConn = null;
            _detectAsm = null;
            // Continue detection loop in same tick
            HandleDetecting(now);
            return;
        }

        // Check timeout for current port
        if (now - _detectStart >= _options.DetectWindow)
        {
            _detectConn.Dispose();
            _detectConn = null;
            _detectAsm = null;
            // Continue detection loop in same tick
            HandleDetecting(now);
            return;
        }

        // Nothing more to do this tick; wait for next tick
    }

    private void OnDetectPacket(byte[] packet)
    {
        // Connect immediately using the packet that just arrived
        ConnectCandidate(_currentTickTime);
    }

    private void ConnectCandidate(TimeSpan now)
    {
        // Dispose any previous connection
        DisposeCurrentConnection();

        // Set new connection and assembler
        _connection = _detectConn;
        _assembler = _detectAsm;
        _connectedPort = _detectPortName;
        _lastPacketTime = now;

        // Forward packets
        _assembler?.PacketReceived += ForwardPacket;

        // Clean up detection resources
        DisposeDetectionResources();

        // Reset backoff
        _backoff = TimeSpan.Zero;

        _state = ConnectionState.Connected;
    }

    private void DisposeDetectionResources()
    {
        _detectConn?.Dispose();
        _detectConn = null;
        if (_detectAsm != null)
        {
            _detectAsm.PacketReceived -= OnDetectPacket;
            _detectAsm = null;
        }
        _detectPortName = null;
        _detectPorts = null;
        _detectIndex = 0;
    }

    #endregion

    #region Connected

    private TimeSpan? _lastPacketTime;

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
            return;

        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
                _assembler.Feed(data);
        }
        catch (IOException)
        {
            TransitionToWaiting(now);
            return;
        }

        if (_lastPacketTime.HasValue && now - _lastPacketTime >= _options.SilenceTimeout)
            TransitionToWaiting(now);
    }

    #endregion

    #region Waiting

    private void HandleWaiting(TimeSpan now)
    {
        if (now >= _waitingUntil)
        {
            StartDetecting(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        DisposeCurrentConnection();
        DisposeDetectionResources();

        _state = ConnectionState.WaitingToRetry;
        if (_backoff == TimeSpan.Zero)
            _backoff = _options.InitialBackoff;
        else
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _waitingUntil = now + _backoff;
    }

    #endregion

    #region Helpers

    private void DisposeCurrentConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler?.PacketReceived -= ForwardPacket;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
    }

    private void ForwardPacket(byte[] packet)
    {
        _lastPacketTime = _currentTickTime;
        PacketReceived?.Invoke(packet);
    }

    #endregion
}
