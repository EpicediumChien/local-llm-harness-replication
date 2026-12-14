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
    private string? _connectedPortName;
    private bool _disposed;

    private ISerialConnection? _connection;
    private readonly PacketAssembler _assembler = new PacketAssembler();
    private readonly Queue<byte[]> _packetQueue = new Queue<byte[]>();
    private TimeSpan? _detectionStartTime;
    private TimeSpan? _waitUntil;
    private TimeSpan _currentBackoff;
    private TimeSpan _lastPacketTime;

    public event Action<byte[]>? PacketReceived;

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPortName;
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
        _assembler.PacketReceived += OnAssemblerPacket;
    }

    public void Tick(TimeSpan now)
    {
        if (_disposed) return;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                HandleDetecting(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _waitUntil!)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        DisposeConnection();
        _detectionStartTime = now;
        _state = ConnectionState.Detecting;
        // Attempt to open ports immediately
        TryOpenNextPort(now);
    }

    private void HandleDetecting(TimeSpan now)
    {
        if (_connection == null)
        {
            // No port yet, try to open one
            if (!TryOpenNextPort(now))
            {
                // No ports available, schedule retry
                ScheduleRetry(now);
                return;
            }
        }

        // Read data if still within detection window
        if (now - _detectionStartTime! > _options.DetectWindow)
        {
            ScheduleRetry(now);
            return;
        }

        ReadAndFeed(now);
        ProcessPackets(now);
    }

    private bool TryOpenNextPort(TimeSpan now)
    {
        var ports = _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        foreach (var port in ports)
        {
            try
            {
                var conn = _provider.TryOpen(port);
                if (conn != null)
                {
                    _connection = conn;
                    _connectedPortName = port; // set in case detection succeeds
                    _detectionStartTime = now; // reset start time for this port
                    return true;
                }
            }
            catch (IOException)
            {
                // Treat as failure to open; continue to next port
            }
        }
        return false;
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            // Should not happen, but fallback
            ScheduleRetry(now);
            return;
        }

        ReadAndFeed(now);
        ProcessPackets(now);

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            // Lost connection due to silence
            HandleLoss(now);
        }
    }

    private void ReadAndFeed(TimeSpan now)
    {
        if (_connection == null) return;
        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler.Feed(data);
            }
        }
        catch (IOException)
        {
            // Device removed
            HandleLoss(now);
        }
    }

    private void ProcessPackets(TimeSpan now)
    {
        while (_packetQueue.Count > 0)
        {
            var packet = _packetQueue.Dequeue();
            if (_state == ConnectionState.Detecting)
            {
                // Successful detection
                _state = ConnectionState.Connected;
                _lastPacketTime = now;
                // Reset backoff after successful connection
                _currentBackoff = _options.InitialBackoff;
                PacketReceived?.Invoke(packet);
            }
            else if (_state == ConnectionState.Connected)
            {
                _lastPacketTime = now;
                PacketReceived?.Invoke(packet);
            }
            // Ignore packets in other states
        }
    }

    private void OnAssemblerPacket(byte[] packet)
    {
        _packetQueue.Enqueue(packet);
    }

    private void ScheduleRetry(TimeSpan now)
    {
        DisposeConnection();
        _state = ConnectionState.WaitingToRetry;
        _connectedPortName = null;
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void HandleLoss(TimeSpan now)
    {
        ScheduleRetry(now);
    }

    private void DisposeConnection()
    {
        if (_connection != null)
        {
            try { _connection.Dispose(); } catch { /* ignore */ }
            _connection = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeConnection();
    }
}
