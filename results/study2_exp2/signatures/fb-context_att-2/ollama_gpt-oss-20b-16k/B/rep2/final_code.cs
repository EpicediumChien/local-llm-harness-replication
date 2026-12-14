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
    private Queue<string>? _detectionPorts; // ports to try in current detection attempt
    private TimeSpan _currentBackoff;
    private TimeSpan _lastPacketTime;
    private string? _currentPortName; // port currently opened during detection

    private TimeSpan? _waitUntil;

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
                HandleDetecting(now);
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
        // Prepare ordered port list
        _detectionPorts = _provider.GetPortNames()
                                   .OrderBy(p => p, StringComparer.Ordinal)
                                   .ToList()
                                   .ToQueue();
        _currentPortName = null;
    }

    private void HandleDetecting(TimeSpan now)
    {
        if (_detectionPorts == null || _detectionPorts.Count == 0)
        {
            // All ports attempted without success
            ScheduleRetry(now);
            return;
        }

        while (_detectionPorts.Count > 0)
        {
            var port = _detectionPorts.Dequeue();
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
            }
            catch (IOException)
            {
                // Treat open failure as not the IMU port
                conn = null;
            }

            if (conn == null) continue; // try next port in same tick

            // Read once from the opened connection
            bool readFailed = false;
            byte[] data = Array.Empty<byte>();
            try
            {
                data = conn.ReadAvailable();
            }
            catch (IOException)
            {
                readFailed = true;
            }

            if (readFailed)
            {
                conn.Dispose();
                continue; // try next port
            }

            if (data.Length > 0)
                _assembler.Feed(data);

            if (_packetQueue.Count > 0)
            {
                // Successful detection
                _connection = conn;
                _currentPortName = port;
                _state = ConnectionState.Detecting; // remains until ProcessPackets changes
                // Process packets (will set Connected state)
                ProcessPackets(now);
                // Connection established, no need to try other ports
                return;
            }

            // No packet, close and continue with next port
            conn.Dispose();
        }

        // All ports tried, none succeeded
        ScheduleRetry(now);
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
            _assembler.Feed(data);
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

// Extension method to convert List<string> to Queue<string>
static class QueueExtensions
{
    public static Queue<T> ToQueue<T>(this List<T> list) => new Queue<T>(list);
}
