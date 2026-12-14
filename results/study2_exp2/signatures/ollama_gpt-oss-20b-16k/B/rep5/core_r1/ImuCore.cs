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
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private string? _connectedPort;

    // Detection state
    private IReadOnlyList<string> _portList = Array.Empty<string>();
    private int _detectionIndex;
    private TimeSpan? _detectionStart;

    // Waiting state
    private TimeSpan? _waitStart;
    private TimeSpan _currentBackoff = TimeSpan.Zero;

    // Packet timing
    private TimeSpan? _lastPacketTime;
    private TimeSpan _pendingTick;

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
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                HandleDetection(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleWaiting(now);
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _portList = _provider.GetPortNames()
                             .OrderBy(p => p, StringComparer.Ordinal)
                             .ToArray();
        _detectionIndex = 0;
        _detectionStart = null;
        _connection = null;
        _assembler = null;
        _waitStart = null;
        _state = ConnectionState.Detecting;
    }

    private void HandleDetection(TimeSpan now)
    {
        // No more ports to try
        if (_detectionIndex >= _portList.Count)
        {
            TransitionToWaiting(now);
            return;
        }

        // Open next port if not already open
        if (_connection == null)
        {
            string portName = _portList[_detectionIndex];
            ISerialConnection? conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                // Immediate retry with next port
                _detectionIndex++;
                HandleDetection(now);
                return;
            }

            _connection = conn;
            _assembler = new PacketAssembler();
            _detectionStart = now;
        }

        // Read from the port
        byte[] data;
        try
        {
            data = _connection!.ReadAvailable();
        }
        catch (IOException)
        {
            CloseCurrentConnection();
            _detectionIndex++;
            HandleDetection(now);
            return;
        }

        if (data.Length > 0)
        {
            byte[]? packet = null;
            void TempHandler(byte[] p) => packet = p;
            _assembler!.PacketReceived += TempHandler;
            _assembler.Feed(data);
            _assembler.PacketReceived -= TempHandler;

            if (packet != null)
            {
                // Successful detection
                _connectedPort = _portList[_detectionIndex];
                _lastPacketTime = now;
                _assembler.PacketReceived += PacketAssemblerReceived;
                _state = ConnectionState.Connected;
                _currentBackoff = _options.InitialBackoff;
                return;
            }
        }

        // Check detection window
        if (_detectionStart.HasValue && now - _detectionStart.Value >= _options.DetectWindow)
        {
            CloseCurrentConnection();
            _detectionIndex++;
            HandleDetection(now);
            return;
        }

        // Still detecting; remain in state
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            CloseCurrentConnection();
            TransitionToWaiting(now);
            return;
        }

        _pendingTick = now;
        if (data.Length > 0)
        {
            _assembler!.Feed(data);
            // _lastPacketTime will be updated in PacketAssemblerReceived
        }

        // Silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            CloseCurrentConnection();
            TransitionToWaiting(now);
        }
    }

    private void HandleWaiting(TimeSpan now)
    {
        if (_waitStart.HasValue && now - _waitStart.Value >= _currentBackoff)
        {
            StartDetection(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        if (_waitStart.HasValue)
        {
            // Already waiting; double backoff
            _currentBackoff = TimeSpan.FromTicks(
                Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        }
        else
        {
            _currentBackoff = _options.InitialBackoff;
        }

        _waitStart = now;
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    private void CloseCurrentConnection()
    {
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
    }

    private void PacketAssemblerReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketTime = _pendingTick;
    }

    public void Dispose()
    {
        CloseCurrentConnection();
        _state = ConnectionState.NotStarted;
        _waitStart = null;
    }
}
