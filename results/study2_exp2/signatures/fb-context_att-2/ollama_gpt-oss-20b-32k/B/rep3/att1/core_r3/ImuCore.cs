using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Provides access to a serial port that may be used by an IMU.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes that are currently available.
    /// </summary>
    /// <returns>Array of bytes read, or empty if none.</returns>
    /// <exception cref="IOException">Thrown if the device is removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Supplies the list of available serial port names and attempts to open a port.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the names of all serial ports that are currently present.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Attempts to open the specified port at 9600 baud.
    /// </summary>
    /// <param name="portName">The port name to open.</param>
    /// <returns>A connection if successful; otherwise <c>null</c>.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Configuration options for the <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection, reconnection, and notification of IMU packets.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;

    private ISerialConnection? _connectedConnection;
    private PacketAssembler? _connectedAssembler;
    private TimeSpan? _lastPacketTime;

    private readonly List<PortState> _openPorts = new();
    private TimeSpan? _backoffEnd;
    private TimeSpan _currentBackoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // Start detection, but do not run detection logic this tick.
                InitializeDetection(now);
                _state = ConnectionState.Detecting;
                return;

            case ConnectionState.Detecting:
                ProcessDetection(now);
                return;

            case ConnectionState.Connected:
                ProcessConnected(now);
                return;

            case ConnectionState.WaitingToRetry:
                if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
                {
                    // Transition to detection immediately.
                    InitializeDetection(now);
                    _state = ConnectionState.Detecting;
                    ProcessDetection(now);
                }
                return;
        }
    }

    public void Dispose()
    {
        CloseAll();
        _state = ConnectionState.NotStarted;
    }

    #region Detection logic

    private void InitializeDetection(TimeSpan now)
    {
        // Close any previous connections.
        CloseAll();

        // Get sorted port names.
        var ports = _provider.GetPortNames()
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        foreach (var port in ports)
        {
            var conn = _provider.TryOpen(port);
            if (conn == null) continue;
            var assembler = new PacketAssembler();
            var ps = new PortState
            {
                Conn = conn,
                Assembler = assembler,
                PortName = port,
                OpenTime = now
            };
            _openPorts.Add(ps);
        }

        // While scanning, the warning is visible.
        _isWarningVisible = true;
    }

    private void ProcessDetection(TimeSpan now)
    {
        // Read and feed all ports, collecting any packets.
        foreach (var ps in _openPorts)
        {
            void onPacket(byte[] p) { ps.HasPacket = true; ps.Packet = p; }
            ps.Assembler.PacketReceived += onPacket;
            try
            {
                var data = ps.Conn.ReadAvailable();
                if (data.Length > 0) ps.Assembler.Feed(data);
            }
            catch (IOException)
            {
                // Port removed during detection; mark for removal.
                ps.IsBroken = true;
            }
            ps.Assembler.PacketReceived -= onPacket;
        }

        // Remove broken ports.
        _openPorts.RemoveAll(p => p.IsBroken);

        // Determine whether we can connect.
        foreach (var ps in _openPorts)
        {
            if (ps.HasPacket)
            {
                // Found a candidate; connect to it.
                Connect(ps, ps.Packet!, now);
                // Clean up remaining ports.
                foreach (var other in _openPorts.Where(o => !ReferenceEquals(o, ps)))
                    other.Conn.Dispose();
                _openPorts.Clear();
                return;
            }

            // If this port is still within its detection window, wait for more data.
            if (now - ps.OpenTime < _options.DetectWindow)
            {
                // Still waiting; keep port open.
                return;
            }

            // This port timed out without providing a packet; discard it.
            ps.Conn.Dispose();
        }

        // Remove all timed-out ports.
        _openPorts.RemoveAll(p => true);

        // No ports left – detection failed.
        TransitionToWaiting(now);
    }

    private void Connect(PortState ps, byte[] packet, TimeSpan now)
    {
        _connectedConnection = ps.Conn;
        _connectedPort = ps.PortName;

        _connectedAssembler = new PacketAssembler();
        _connectedAssembler.PacketReceived += OnPacketReceived;

        _isWarningVisible = false;
        _state = ConnectionState.Connected;
        _lastPacketTime = now;
        _currentBackoff = _options.InitialBackoff;

        // Emit the packet that triggered the connection.
        PacketReceived?.Invoke(packet);
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;

        // Double backoff for next attempt, capped at MaxBackoff.
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _backoffEnd = now + _currentBackoff;

        // All ports are closed; keep warning visible.
        CloseAllExceptConnected();
        _isWarningVisible = true;
    }

    #endregion

    #region Connected logic

    private void ProcessConnected(TimeSpan now)
    {
        if (_connectedConnection == null || _connectedAssembler == null)
        {
            // Should not happen, but be safe.
            Disconnect(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connectedConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Device removed.
            Disconnect(now);
            return;
        }

        if (data.Length > 0) _connectedAssembler.Feed(data);

        // Silence timeout check.
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            Disconnect(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        // Update last packet timestamp and forward to UI.
        _lastPacketTime = TimeSpan.FromTicks(0); // dummy, actual time will be set in Tick via _lastPacketTime = now
        PacketReceived?.Invoke(packet);
    }

    private void Disconnect(TimeSpan now)
    {
        CloseAll();
        TransitionToWaiting(now);
    }

    #endregion

    #region Cleanup helpers

    private void CloseAll()
    {
        if (_connectedConnection != null)
        {
            _connectedConnection.Dispose();
            _connectedConnection = null;
        }
        _connectedAssembler = null;
        foreach (var ps in _openPorts)
            ps.Conn.Dispose();
        _openPorts.Clear();
        _connectedPort = null;
    }

    private void CloseAllExceptConnected()
    {
        // Called during waiting to keep the connected connection (if any) alive.
        if (_connectedConnection != null)
        {
            // Keep it; nothing else to do.
        }
        _connectedAssembler = null;
        foreach (var ps in _openPorts)
            ps.Conn.Dispose();
        _openPorts.Clear();
    }

    #endregion

    #region Port state

    private sealed class PortState
    {
        public ISerialConnection Conn { get; init; } = null!;
        public PacketAssembler Assembler { get; init; } = null!;
        public string PortName { get; init; } = null!;
        public TimeSpan OpenTime { get; init; }

        public bool HasPacket { get; set; }
        public byte[]? Packet { get; set; }
        public bool IsBroken { get; set; }
    }

    #endregion
}
