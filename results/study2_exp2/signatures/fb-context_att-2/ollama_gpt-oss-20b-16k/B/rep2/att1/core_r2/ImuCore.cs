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

    private string? _currentPortName; // port currently opened during detection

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

        if (_state == ConnectionState.NotStarted)
        {
            StartDetection(now);
            // Immediately attempt detection; any failure will schedule retry.
            HandleDetecting(now);
            return;
        }

        switch (_state)
        {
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
                    HandleDetecting(now);
                }
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        DisposeConnection();
        _detectionStartTime = now;
        _state = ConnectionState.Detecting;
        _currentPortName = null;
    }

    private void HandleDetecting(TimeSpan now)
    {
        if (_detectionStartTime == null) return;

        // If detection window has passed, schedule retry
        if (now - _detectionStartTime! > _options.DetectWindow)
        {
            ScheduleRetry(now);
            return;
        }

        // Iterate over ports in ascending order and try each once per tick
        var ports = _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        foreach (var port in ports)
        {
            // Skip already tried port in this detection attempt
            if (port == _currentPortName) continue;

            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
            }
            catch (IOException)
            {
                // Treat as failure to open; skip
                conn = null;
            }

            if (conn == null) continue;

            // Attempt to read once
            bool readFailed = false;
            try
            {
                ReadAndFeed(now);
            }
            catch (IOException)
            {
                readFailed = true;
            }

            if (readFailed)
            {
                conn.Dispose();
                continue;
            }

            // If a packet was received, detection succeeds
            if (_packetQueue.Count > 0)
            {
                _connection = conn;
                _currentPortName = port;
                // Connection will become active in ProcessPackets
                break;
            }

            // No packet, close and continue
            conn.Dispose();
        }

        // If no connection opened successfully
        if (_connection == null)
        {
            ScheduleRetry(now);
        }
        else
        {
            // Process any packets received during this tick
            ProcessPackets(now);
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            ScheduleRetry(now);
            return;
        }

        bool readFailed = false;
        try
        {
            ReadAndFeed(now);
        }
        catch (IOException)
        {
            readFailed = true;
        }

        if (readFailed)
        {
            ScheduleRetry(now);
            return;
        }

        ProcessPackets(now);

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            ScheduleRetry(now);
        }
    }

    private void ReadAndFeed(TimeSpan now)
    {
        if (_connection == null) return;
        var data = _connection.ReadAvailable();
        if (data.Length > 0)
        {
            _assembler.Feed(data);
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
                _connectedPortName = _currentPortName;
                _lastPacketTime = now;
                _currentBackoff = _options.InitialBackoff;
                PacketReceived?.Invoke(packet);
            }
            else if (_state == ConnectionState.Connected)
            {
                _lastPacketTime = now;
                PacketReceived?.Invoke(packet);
            }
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
        _currentPortName = null;
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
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
