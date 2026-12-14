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

    private ConnectionState _state;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private TimeSpan? _lastPacketTime;

    private TimeSpan _backoff;
    private TimeSpan? _nextRetryAt;

    // Detection helpers
    private List<(string PortName, ISerialConnection Conn, PacketAssembler Assembler, byte[] Packet)> _candidates = new();
    private TimeSpan? _detectWindowDeadline;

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
                // If waiting for detection window to expire
                if (_detectWindowDeadline.HasValue && now >= _detectWindowDeadline.Value)
                {
                    // Connect to the first candidate
                    var cand = _candidates[0];
                    ConnectCandidate(cand, now);
                }
                else
                {
                    Detect(now);
                }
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
        // If already waiting for detection window, skip scanning
        if (_detectWindowDeadline.HasValue) return;

        // Clear previous candidates
        _candidates.Clear();

        var ports = _provider.GetPortNames()
            .OrderBy(p => p)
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
                // Ignore open exceptions
            }

            if (conn == null) continue;

            var assembler = new PacketAssembler();
            byte[]? packet = null;
            Action<byte[]>? handler = null;
            try
            {
                handler = p => packet = p;
                assembler.PacketReceived += handler;
                byte[] data = conn.ReadAvailable();
                assembler.Feed(data);
            }
            catch
            {
                // Read error or other I/O error
                conn.Dispose();
                if (handler != null) assembler.PacketReceived -= handler;
                continue;
            }
            finally
            {
                if (handler != null) assembler.PacketReceived -= handler;
            }

            if (packet != null)
            {
                _candidates.Add((port, conn, assembler, packet));
            }
            else
            {
                // No packet, close connection
                conn.Dispose();
            }
        }

        if (_candidates.Count == 0)
        {
            SetWaiting(now);
        }
        else if (_candidates.Count == 1)
        {
            ConnectCandidate(_candidates[0], now);
        }
        else
        {
            // Multiple candidates – wait for detection window before deciding
            _detectWindowDeadline = now + _options.DetectWindow;
        }
    }

    private void ConnectCandidate((string PortName, ISerialConnection Conn, PacketAssembler Assembler, byte[] Packet) cand, TimeSpan now)
    {
        // Dispose other candidate connections
        foreach (var c in _candidates)
        {
            if (!ReferenceEquals(c.Conn, cand.Conn))
            {
                c.Conn.Dispose();
            }
        }

        _connection = cand.Conn;
        _assembler = cand.Assembler;
        _connectedPort = cand.PortName;
        _lastPacketTime = now;
        _state = ConnectionState.Connected;
        _backoff = _options.InitialBackoff;

        // Clean up detection helpers
        _detectWindowDeadline = null;
        _candidates.Clear();

        // Emit the initial packet
        PacketReceived?.Invoke(cand.Packet);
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
            // Read error -> consider connection lost
            Disconnect();
            SetWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            byte[]? packet = null;
            Action<byte[]>? handler = null;
            try
            {
                handler = p => packet = p;
                _assembler.PacketReceived += handler;
                _assembler.Feed(data);
            }
            finally
            {
                if (handler != null) _assembler.PacketReceived -= handler;
            }

            if (packet != null)
            {
                _lastPacketTime = now;
                PacketReceived?.Invoke(packet);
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

        // Reset detection helpers
        _detectWindowDeadline = null;
        _candidates.Clear();
    }

    private void Disconnect()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
        _detectWindowDeadline = null;
        _candidates.Clear();
    }

    public void Dispose()
    {
        Disconnect();
        _state = ConnectionState.NotStarted;
    }
}
