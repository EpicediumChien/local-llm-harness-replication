using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

public interface ISerialConnection : IDisposable
{
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    ISerialConnection? TryOpen(string portName);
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
    private ISerialConnection? _connectedConnection;
    private PacketAssembler? _connectedAssembler;
    private readonly List<PortState> _openPorts = new();
    private TimeSpan? _backoffEnd;
    private TimeSpan _currentBackoff;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _lastTickTime;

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
        _lastTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                InitializeDetection(now);
                // fall through
                goto case ConnectionState.Detecting;

            case ConnectionState.Detecting:
                ProcessDetection(now);
                break;

            case ConnectionState.Connected:
                ProcessConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
                {
                    // Increase backoff for next attempt
                    _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
                    InitializeDetection(now);
                    ProcessDetection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        CloseAll();
    }

    #region Detection Logic

    private void InitializeDetection(TimeSpan now)
    {
        // Close any previously opened ports
        foreach (var ps in _openPorts) ps.Conn.Dispose();
        _openPorts.Clear();

        var ports = _provider.GetPortNames()
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        foreach (var port in ports)
        {
            var conn = _provider.TryOpen(port);
            if (conn != null)
            {
                var ps = new PortState
                {
                    Conn = conn,
                    Assembler = new PacketAssembler(),
                    OpenTime = now,
                    PortName = port
                };
                _openPorts.Add(ps);
            }
        }

        _isWarningVisible = true;
        _state = ConnectionState.Detecting;
    }

    private void ProcessDetection(TimeSpan now)
    {
        if (_openPorts.Count == 0)
        {
            // No ports available – treat as detection failure
            TransitionToWaiting(now);
            return;
        }

        var toRemove = new List<PortState>();

        foreach (var ps in _openPorts)
        {
            bool packetFound = false;
            byte[]? packet = null;

            void onPacket(byte[] p)
            {
                packetFound = true;
                packet = p;
            }

            ps.Assembler.PacketReceived += onPacket;

            try
            {
                var data = ps.Conn.ReadAvailable();
                if (data.Length > 0) ps.Assembler.Feed(data);
            }
            catch (IOException)
            {
                ps.Conn.Dispose();
                toRemove.Add(ps);
                continue;
            }

            if (packetFound && packet != null)
            {
                // Successful detection
                Connect(ps, packet, now);
                // Remove all other open ports
                foreach (var rem in toRemove) rem.Conn.Dispose();
                foreach (var other in _openPorts)
                {
                    if (!ReferenceEquals(other, ps)) other.Conn.Dispose();
                }
                _openPorts.Clear();
                return;
            }

            if (now - ps.OpenTime > _options.DetectWindow)
            {
                ps.Conn.Dispose();
                toRemove.Add(ps);
            }
        }

        foreach (var rem in toRemove) _openPorts.Remove(rem);

        if (_openPorts.Count == 0)
        {
            // All ports timed out or failed – detection failed
            TransitionToWaiting(now);
        }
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

        // Raise the packet that triggered connection
        PacketReceived?.Invoke(packet);
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _backoffEnd = now + _currentBackoff;
        // All ports remain closed
        foreach (var ps in _openPorts) ps.Conn.Dispose();
        _openPorts.Clear();
        _isWarningVisible = true;
    }

    #endregion

    #region Connected Logic

    private void ProcessConnected(TimeSpan now)
    {
        if (_connectedConnection == null || _connectedAssembler == null)
        {
            // Should not happen, but guard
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
            // Device removed
            Disconnect(now);
            return;
        }

        if (data.Length > 0) _connectedAssembler.Feed(data);

        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            // Silence timeout
            Disconnect(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = _lastTickTime;
        PacketReceived?.Invoke(packet);
    }

    private void Disconnect(TimeSpan now)
    {
        CloseAll();
        _state = ConnectionState.WaitingToRetry;
        _backoffEnd = now + _currentBackoff;
        _isWarningVisible = true;
    }

    #endregion

    #region Cleanup

    private void CloseAll()
    {
        if (_connectedConnection != null)
        {
            _connectedConnection.Dispose();
            _connectedConnection = null;
        }
        if (_connectedAssembler != null)
        {
            _connectedAssembler = null;
        }
        foreach (var ps in _openPorts) ps.Conn.Dispose();
        _openPorts.Clear();
        _connectedPort = null;
    }

    #endregion

    #region Helper Types

    private sealed class PortState
    {
        public ISerialConnection Conn { get; init; } = null!;
        public PacketAssembler Assembler { get; init; } = null!;
        public TimeSpan OpenTime { get; init; }
        public string PortName { get; init; } = null!;
    }

    #endregion
}
