using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Public API contracts – unchanged.
/// </summary>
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

/// <summary>
/// Core connection manager implementing FR6–FR8.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private TimeSpan? _lastPacketTime;

    // Backoff for reconnection attempts
    private TimeSpan _backoff;
    private TimeSpan? _nextRetryAt;

    // Detection phase helpers
    private readonly Dictionary<string, (ISerialConnection Conn, PacketAssembler Assembler, byte[]? Packet)> _activePorts
        = new(StringComparer.Ordinal);

    private TimeSpan? _detectDeadline;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                Detect(now);
                break;

            case ConnectionState.Detecting:
                Detect(now);
                break;

            case ConnectionState.Connected:
                ReadAndProcess(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (_nextRetryAt.HasValue && now >= _nextRetryAt.Value)
                {
                    _state = ConnectionState.Detecting;
                    Detect(now);
                }
                break;
        }
    }

    private void Detect(TimeSpan now)
    {
        // If detection has not started yet, open all ports and set deadline
        if (_detectDeadline == null)
        {
            OpenAllPorts();
            _detectDeadline = now + _options.DetectWindow;
        }

        // Read data from all active ports that have not yet yielded a packet
        foreach (var key in _activePorts.Keys.ToList())
        {
            var (conn, assembler, packet) = _activePorts[key];
            if (packet != null) continue; // already found

            byte[] data;
            try
            {
                data = conn.ReadAvailable();
            }
            catch
            {
                // Read error – treat as failure, close this port
                ClosePort(key);
                continue;
            }

            if (data.Length == 0) continue;

            byte[]? pkt = null;
            void handler(byte[] p) => pkt = p;
            try
            {
                assembler.PacketReceived += handler;
                assembler.Feed(data);
            }
            finally
            {
                assembler.PacketReceived -= handler;
            }

            if (pkt != null)
            {
                // Store packet for later connection
                _activePorts[key] = (conn, assembler, pkt);
            }
        }

        // If the detection window has expired, choose candidate or backoff
        if (_detectDeadline.HasValue && now >= _detectDeadline.Value)
        {
            var candidate = _activePorts
                .Where(kvp => kvp.Value.Packet != null)
                .OrderBy(kvp => kvp.Key)   // ascending ordinal order
                .FirstOrDefault();

            if (candidate.Key != null)
            {
                // Connect to first qualifying port
                var (conn, assembler, packet) = candidate.Value;
                ConnectToPort(candidate.Key, conn, assembler, packet, now);
            }
            else
            {
                // No candidate – backoff
                SetWaiting(now);
            }
        }
    }

    private void OpenAllPorts()
    {
        var ports = _provider.GetPortNames()
            .OrderBy(p => p) // keep order for consistency
            .ToArray();

        foreach (var port in ports)
        {
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
            }
            catch
            {
                // Ignore open errors
            }

            if (conn == null) continue;

            var assembler = new PacketAssembler();
            byte[]? pkt = null;
            void handler(byte[] p) => pkt = p;
            try
            {
                assembler.PacketReceived += handler;
                var data = conn.ReadAvailable();
                assembler.Feed(data);
            }
            catch
            {
                // Read error – close and discard
                conn.Dispose();
                continue;
            }
            finally
            {
                assembler.PacketReceived -= handler;
            }

            _activePorts[port] = (conn, assembler, pkt);
        }
    }

    private void ConnectToPort(string port, ISerialConnection conn, PacketAssembler assembler, byte[] packet, TimeSpan now)
    {
        // Dispose other active ports
        foreach (var kvp in _activePorts)
        {
            if (!ReferenceEquals(kvp.Value.Conn, conn))
            {
                kvp.Value.Conn.Dispose();
            }
        }

        // Set connected state
        _connection = conn;
        _assembler = assembler;
        _connectedPort = port;
        _lastPacketTime = now;
        _state = ConnectionState.Connected;
        _backoff = _options.InitialBackoff;

        // Clear detection helpers
        _detectDeadline = null;
        _activePorts.Clear();

        // Emit the packet that triggered connection
        PacketReceived?.Invoke(packet);
    }

    private void ReadAndProcess(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
        {
            SetWaiting(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch
        {
            // Read error – consider connection lost
            Disconnect();
            SetWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            byte[]? pkt = null;
            void handler(byte[] p) => pkt = p;
            try
            {
                _assembler.PacketReceived += handler;
                _assembler.Feed(data);
            }
            finally
            {
                _assembler.PacketReceived -= handler;
            }

            if (pkt != null)
            {
                _lastPacketTime = now;
                PacketReceived?.Invoke(pkt);
            }
        }

        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            Disconnect();
            SetWaiting(now);
        }
    }

    private void SetWaiting(TimeSpan now)
    {
        Disconnect();

        _state = ConnectionState.WaitingToRetry;
        _nextRetryAt = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _detectDeadline = null;
        _activePorts.Clear();
    }

    private void Disconnect()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
        _detectDeadline = null;
        _activePorts.Clear();
    }

    public void Dispose()
    {
        Disconnect();
        _state = ConnectionState.NotStarted;
    }

    // Helper for closing a specific port during detection
    private void ClosePort(string port)
    {
        if (_activePorts.TryGetValue(port, out var entry))
        {
            entry.Conn.Dispose();
            _activePorts.Remove(port);
        }
    }
}
