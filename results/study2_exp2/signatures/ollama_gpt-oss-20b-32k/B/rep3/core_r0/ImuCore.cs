using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

public interface ISerialConnection : IDisposable
{
    // Bytes received since the previous call (empty array if none).
    // Throws System.IO.IOException if the device has been removed.
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    // Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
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

    private byte[]? _pendingPacket;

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
        var ports = _provider.GetPortNames();
        foreach (var port in ports)
        {
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
            }
            catch
            {
                // ignore exceptions from provider
            }

            if (conn == null)
            {
                continue;
            }

            var assembler = new PacketAssembler();
            byte[]? foundPacket = null;
            var handler = new Action<byte[]>(p => foundPacket = p);
            assembler.PacketReceived += handler;

            byte[] data;
            try
            {
                data = conn.ReadAvailable();
            }
            catch
            {
                // read error
                conn.Dispose();
                assembler.PacketReceived -= handler;
                continue;
            }

            assembler.Feed(data);
            assembler.PacketReceived -= handler;

            if (foundPacket != null)
            {
                // Success: keep this connection
                _connection = conn;
                _assembler = assembler;
                _connectedPort = port;
                _lastPacketTime = now;
                _state = ConnectionState.Connected;
                _backoff = _options.InitialBackoff; // reset backoff
                PacketReceived?.Invoke(foundPacket);
                return;
            }

            // No packet: close connection
            conn.Dispose();
        }

        // No port succeeded
        SetWaiting(now);
    }

    private void ReadAndProcess(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
        {
            // Unexpected; transition to waiting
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
            var handler = new Action<byte[]>(p =>
            {
                _lastPacketTime = now;
                _pendingPacket = p;
            });
            _assembler.PacketReceived += handler;
            _assembler.Feed(data);
            _assembler.PacketReceived -= handler;

            if (_pendingPacket != null)
            {
                PacketReceived?.Invoke(_pendingPacket);
                _pendingPacket = null;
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
    }

    private void Disconnect()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
        _pendingPacket = null;
    }

    public void Dispose()
    {
        Disconnect();
        _state = ConnectionState.NotStarted;
    }
}
