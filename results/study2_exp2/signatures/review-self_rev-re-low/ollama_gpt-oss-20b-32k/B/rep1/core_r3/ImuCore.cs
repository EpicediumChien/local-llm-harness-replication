using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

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

        // Open next port if needed
        while (_connection == null)
        {
            if (_portIndex >= _portList.Count)
            {
                // All ports tried without success
                FailDetection(now);
                return;
            }

            string portName = _portList[_portIndex];
            var conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                _portIndex++;
                continue;
            }

            // Open succeeded
            _connection = conn;
            _portOpenTime = now;

            // Prepare assembler and packet handler for detection
            var thisPort = portName;
            var thisConn = conn;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += packet =>
            {
                // On first packet, finish detection immediately
                FinishDetection(thisConn, thisPort, now);
            };
            break;
        }

        // Read data if we have a connection
        if (_connection != null)
        {
            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                // Read error – discard this port and try next
                DisposeCurrent();
                _portIndex++;
                ProcessDetecting(now);
                return;
            }

            if (data.Length > 0)
            {
                _assembler?.Feed(data);
            }

            // If no packet within detect window, fail this port
            if (now - _portOpenTime >= _options.DetectWindow)
            {
                DisposeCurrent();
                _portIndex++;
                ProcessDetecting(now);
                return;
            }
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            // Unexpected; treat as loss
            LoseConnection(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            LoseConnection(now);
            return;
        }

        bool packetReceivedThisTick = false;

        if (data.Length > 0)
        {
            void OnPacket(byte[] packet)
            {
                _lastPacketTime = now;
                PacketReceived?.Invoke(packet);
                packetReceivedThisTick = true;
            }

            // Attach temporary handler to update last packet time
            _assembler!.PacketReceived += OnPacket;
            _assembler.Feed(data);
            _assembler!.PacketReceived -= OnPacket;
        }

        // Silence timeout check
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            LoseConnection(now);
        }
    }

    private void ProcessWaiting(TimeSpan now)
    {
        if (now - _backoffStart >= _backoffDuration)
        {
            // Backoff finished – start detection in same tick
            _state = ConnectionState.Detecting;
            _portList = null;    // force re-enumeration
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
        // Clean any previous connection/assembler
        DisposeCurrent();

        _connection = conn;
        _connectedPort = port;
        _lastPacketTime = now;

        // Set up assembler for normal operation
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += packet =>
        {
            // Update last packet time in subsequent ticks via ProcessConnected
            // The actual update occurs in ProcessConnected; this handler only forwards the packet
            PacketReceived?.Invoke(packet);
        };

        // Reset backoff
        _nextBackoff = _options.InitialBackoff;
        _backoffDuration = _options.InitialBackoff;

        _state = ConnectionState.Connected;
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

    private void OnDetectPacketReceived(byte[] packet) { /* no-op */ }
    private void OnConnectedPacketReceived(byte[] packet) { /* no-op */ }

    public void Dispose()
    {
        DisposeCurrent();
    }
}

public static class PacketValidator
{
    public static bool IsValidChecksum(byte[] packet)
    {
        int sum = 0;
        for (int i = 0; i < 10; i++) sum += packet[i];
        return (sum & 0xFF) == packet[10];
    }
}

public sealed class PacketAssembler
{
    private const int PacketLength = 11;
    private readonly byte[] _buffer = new byte[PacketLength];
    private int _count;

    public event Action<byte[]>? PacketReceived;

    public void Feed(byte[] data)
    {
        foreach (byte b in data)
        {
            if (_count == 0 && b != 0x55) continue;
            _buffer[_count++] = b;
            if (_count < PacketLength) continue;
            _count = 0;
            if (!PacketValidator.IsValidChecksum(_buffer)) continue;
            PacketReceived?.Invoke((byte[])_buffer.Clone());
        }
    }
}
