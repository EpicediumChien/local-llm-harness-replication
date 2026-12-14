using System;
using System.Collections.Generic;
using System.Linq;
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

    private ConnectionState _state = ConnectionState.NotStarted;
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    // Connected connection and assembler
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection state
    private List<string> _sortedPorts = new();
    private int _currentPortIndex = 0;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _currentAssembler;
    private string? _currentPortName;
    private TimeSpan _detectionStartTime;

    // Backoff and wait
    private TimeSpan _backoffDuration;
    private TimeSpan _waitStart;
    private TimeSpan _nextBackoff;

    // Tick timing
    private TimeSpan _lastTick;

    // Last packet time for silence detection
    private TimeSpan? _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _nextBackoff = _options.InitialBackoff;
    }

    public void Tick(TimeSpan now)
    {
        _lastTick = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // First tick starts detection
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                HandleDetectionTick(now);
                break;
            case ConnectionState.Connected:
                HandleConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                if (now - _waitStart >= _backoffDuration)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _sortedPorts = _provider.GetPortNames()
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        _currentPortIndex = 0;
        // _backoffDuration is already set by TransitionToWaiting or defaults
        DetectNextPort(now);
    }

    private void DetectNextPort(TimeSpan now)
    {
        if (_currentPortIndex >= _sortedPorts.Count)
        {
            // No more ports: detection failed
            TransitionToWaiting(now);
            return;
        }

        _currentPortName = _sortedPorts[_currentPortIndex];
        var conn = _provider.TryOpen(_currentPortName);
        if (conn == null)
        {
            // Open failed, try next
            MoveToNextPort(now);
            return;
        }

        _currentConnection = conn;
        _currentAssembler = new PacketAssembler();
        _currentAssembler.PacketReceived += OnPacketReceivedFromAssembler;
        _detectionStartTime = now;

        try
        {
            var data = conn.ReadAvailable();
            _currentAssembler.Feed(data);
        }
        catch (IOException)
        {
            // Reading error while detecting
            CloseCurrentDetectionConnection();
            MoveToNextPort(now);
        }
    }

    private void HandleDetectionTick(TimeSpan now)
    {
        if (_state != ConnectionState.Detecting)
            return;

        if (_currentConnection == null || _currentAssembler == null)
            return;

        try
        {
            var data = _currentConnection.ReadAvailable();
            _currentAssembler.Feed(data);
        }
        catch (IOException)
        {
            // Lost during detection
            CloseCurrentDetectionConnection();
            MoveToNextPort(now);
            return;
        }

        // Check detection window
        if (now - _detectionStartTime > _options.DetectWindow)
        {
            CloseCurrentDetectionConnection();
            MoveToNextPort(now);
        }
    }

    private void HandleConnectedTick(TimeSpan now)
    {
        if (_state != ConnectionState.Connected)
            return;

        try
        {
            var data = _connection!.ReadAvailable();
            _assembler!.Feed(data);
        }
        catch (IOException)
        {
            // Lost connection
            HandleConnectionLoss(now);
            return;
        }

        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
        {
            HandleConnectionLoss(now);
        }
    }

    private void MoveToNextPort(TimeSpan now)
    {
        _currentPortIndex++;
        if (_currentPortIndex < _sortedPorts.Count)
        {
            DetectNextPort(now);
        }
        else
        {
            TransitionToWaiting(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseCurrentDetectionConnection();
        _state = ConnectionState.WaitingToRetry;
        _waitStart = now;
        _backoffDuration = _nextBackoff;
        // Double for next wait
        _nextBackoff = TimeSpan.FromTicks(Math.Min(
            _nextBackoff.Ticks * 2,
            _options.MaxBackoff.Ticks));
        _currentPortIndex = 0;
    }

    private void CloseCurrentDetectionConnection()
    {
        if (_currentAssembler != null)
        {
            _currentAssembler.PacketReceived -= OnPacketReceivedFromAssembler;
            _currentAssembler = null;
        }
        if (_currentConnection != null)
        {
            try { _currentConnection.Dispose(); } catch { }
            _currentConnection = null;
        }
        _currentPortName = null;
    }

    private void OnPacketReceivedFromAssembler(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            // Transition to connected
            _state = ConnectionState.Connected;
            _connectedPort = _currentPortName;
            _connection = _currentConnection;
            _assembler = _currentAssembler;
            _lastPacketTime = _lastTick;
            // Reset backoff for future reconnections
            _nextBackoff = _options.InitialBackoff;

            // Clear detection-specific references
            if (_currentAssembler != null)
            {
                _currentAssembler.PacketReceived -= OnPacketReceivedFromAssembler;
                _currentAssembler = null;
            }
            _currentConnection = null;
            _currentPortName = null;
        }

        if (_state == ConnectionState.Connected)
        {
            PacketReceived?.Invoke(packet);
        }
    }

    private void HandleConnectionLoss(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;
        _lastPacketTime = null;
        _state = ConnectionState.WaitingToRetry;
        _waitStart = now;
        _backoffDuration = _nextBackoff;
        // Double for next wait
        _nextBackoff = TimeSpan.FromTicks(Math.Min(
            _nextBackoff.Ticks * 2,
            _options.MaxBackoff.Ticks));
        _currentPortIndex = 0;
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _currentConnection?.Dispose();
    }
}
