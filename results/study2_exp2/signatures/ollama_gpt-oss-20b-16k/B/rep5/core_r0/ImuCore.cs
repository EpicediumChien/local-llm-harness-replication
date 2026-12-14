using System;
using System.Collections.Generic;
using System.IO;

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

    private TimeSpan? _detectionStart; // per-port detection start time
    private int _detectionIndex; // index in sorted port list
    private IReadOnlyList<string> _portList = Array.Empty<string>();

    private TimeSpan? _waitStart;
    private TimeSpan _backoff = TimeSpan.Zero;

    private TimeSpan? _lastPacketTime;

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
                // Start detection immediately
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
        // Prepare detection variables
        _portList = _provider.GetPortNames()
                               .OrderBy(p => p, StringComparer.Ordinal)
                               .ToArray();
        _detectionIndex = 0;
        _detectionStart = null;
        _connection = null;
        _assembler = null;
        _state = ConnectionState.Detecting;
    }

    private void HandleDetection(TimeSpan now)
    {
        if (_detectionIndex >= _portList.Count)
        {
            // No ports succeeded -> go to waiting with backoff
            TransitionToWaiting(now);
            return;
        }

        // If we don't have an open connection, try next port
        if (_connection == null)
        {
            string portName = _portList[_detectionIndex];
            ISerialConnection? conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                // Failed to open, try next port in same tick
                _detectionIndex++;
                HandleDetection(now); // recurse to continue immediately
                return;
            }

            // Open succeeded
            _connection = conn;
            _assembler = new PacketAssembler();
            _detectionStart = now;
        }

        // Read and feed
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
            // Use temporary handler to capture packet
            byte[]? packet = null;
            void Handler(byte[] p) => packet = p;
            _assembler!.PacketReceived += Handler;
            _assembler.Feed(data);
            _assembler.PacketReceived -= Handler;

            if (packet != null)
            {
                // Successful detection
                _connectedPort = _portList[_detectionIndex];
                _lastPacketTime = now;
                _assembler.PacketReceived += PacketReceived?.Invoke;
                _state = ConnectionState.Connected;
                // Reset backoff
                _backoff = _options.InitialBackoff;
                return;
            }
        }

        // Check detection window timeout
        if (_detectionStart.HasValue && now - _detectionStart.Value >= _options.DetectWindow)
        {
            CloseCurrentConnection();
            _detectionIndex++;
            HandleDetection(now);
            return;
        }

        // Stay in detecting state
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null)
        {
            // Should not happen, but recover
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
            // Device removed
            CloseCurrentConnection();
            TransitionToWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler!.Feed(data);
            _lastPacketTime = now; // reset silence timer on any packet
        }

        // Silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            // Lost data
            CloseCurrentConnection();
            TransitionToWaiting(now);
        }
    }

    private void HandleWaiting(TimeSpan now)
    {
        if (_waitStart.HasValue && now - _waitStart.Value >= _backoff)
        {
            StartDetection(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        // Double backoff for next wait, capped at MaxBackoff
        _backoff = _options.InitialBackoff;
        if (_waitStart.HasValue)
        {
            // Already waiting, double
            _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
        }
        else
        {
            // First time waiting after detection failure
            _backoff = _options.InitialBackoff;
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
    }

    public void Dispose()
    {
        CloseCurrentConnection();
        _state = ConnectionState.NotStarted;
    }
}
