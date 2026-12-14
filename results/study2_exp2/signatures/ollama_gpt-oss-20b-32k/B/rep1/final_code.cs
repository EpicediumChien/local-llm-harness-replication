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

    private bool _warningVisible = true;
    public bool IsWarningVisible => _warningVisible;

    private readonly List<string> _detectPorts = new();
    private int _detectIndex;
    private ISerialConnection? _detectConnection;
    private PacketAssembler? _detectAssembler;
    private TimeSpan _detectStart;
    private Action<byte[]>? _detectPacketHandler;

    private ISerialConnection? _currentConnection;
    private PacketAssembler? _currentAssembler;
    private Action<byte[]>? _connectedPacketHandler;

    private TimeSpan? _backoffStart;
    private TimeSpan _currentBackoff = TimeSpan.Zero;

    private TimeSpan? _lastPacketTime;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                // fall through to detection
                goto case ConnectionState.Detecting;

            case ConnectionState.Detecting:
                AdvanceDetection(now);
                break;

            case ConnectionState.Connected:
                ProcessConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleBackoff(now);
                break;
        }

        UpdateWarning(now);
    }

    private void UpdateWarning(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.Connected:
                if (!_lastPacketTime.HasValue)
                {
                    _warningVisible = true;
                }
                else
                {
                    _warningVisible = now - _lastPacketTime.Value > _options.SilenceTimeout;
                }
                break;
            default:
                _warningVisible = true;
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _detectPorts.Clear();
        foreach (var p in _provider.GetPortNames())
            _detectPorts.Add(p);
        _detectPorts.Sort(StringComparer.Ordinal);
        _detectIndex = 0;
        _detectConnection?.Dispose();
        _detectConnection = null;
        _detectAssembler = null;
        _detectStart = default;
        _detectPacketHandler = null;
        _state = ConnectionState.Detecting;
    }

    private void AdvanceDetection(TimeSpan now)
    {
        // Try to open next port if we don't have a detection connection yet
        while (_detectConnection == null && _detectIndex < _detectPorts.Count)
        {
            var port = _detectPorts[_detectIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null) continue; // try next port immediately

            _detectConnection = conn;
            _detectAssembler = new PacketAssembler();
            _detectStart = now;

            _detectPacketHandler = packet =>
            {
                // Valid packet detected – establish connection
                Connect(port, _detectConnection!, _detectAssembler!, now);
            };
            _detectAssembler.PacketReceived += _detectPacketHandler;
            break;
        }

        if (_detectConnection == null)
        {
            // All ports exhausted – start waiting
            TransitionToWaiting(now);
            return;
        }

        // Read available data from the detection port
        byte[] data;
        try
        {
            data = _detectConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Read failed – treat as failed port
            DisposeDetection();
            AdvanceDetection(now); // retry immediately
            return;
        }

        if (data.Length > 0)
        {
            _detectAssembler!.Feed(data);
            // If packet received, Connect will have been invoked via handler
            if (_state == ConnectionState.Connected) return;
        }

        // Check detection window timeout
        if (now - _detectStart >= _options.DetectWindow)
        {
            DisposeDetection();
            AdvanceDetection(now); // try next port or fail
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        byte[] data;
        try
        {
            data = _currentConnection!.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            DisposeCurrent();
            TransitionToWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _currentAssembler!.Feed(data);
            // PacketReceived event handled by assembler
            _lastPacketTime = now;
        }
    }

    private void HandleBackoff(TimeSpan now)
    {
        if (_backoffStart.HasValue && now - _backoffStart.Value >= _currentBackoff)
        {
            // Time to attempt detection again
            StartDetection(now);
            // Process detection in the same tick to catch immediate success
            AdvanceDetection(now);
        }
    }

    private void Connect(string portName, ISerialConnection conn, PacketAssembler assembler, TimeSpan now)
    {
        // Clean any previous connections
        DisposeCurrent();
        DisposeDetection();

        _connectedPort = portName;
        _currentConnection = conn;
        _currentAssembler = assembler;
        _lastPacketTime = now;

        _connectedPacketHandler = packet => PacketReceived?.Invoke(packet);
        _currentAssembler.PacketReceived += _connectedPacketHandler;

        _state = ConnectionState.Connected;
        _backoffStart = null;
        _currentBackoff = TimeSpan.Zero;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        DisposeDetection();
        _state = ConnectionState.WaitingToRetry;
        _backoffStart = now;
        if (_currentBackoff == TimeSpan.Zero)
            _currentBackoff = _options.InitialBackoff;
        else
            _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void DisposeDetection()
    {
        if (_detectAssembler != null && _detectPacketHandler != null)
            _detectAssembler.PacketReceived -= _detectPacketHandler;
        _detectConnection?.Dispose();
        _detectConnection = null;
        _detectAssembler = null;
        _detectPacketHandler = null;
    }

    private void DisposeCurrent()
    {
        if (_currentAssembler != null && _connectedPacketHandler != null)
            _currentAssembler.PacketReceived -= _connectedPacketHandler;
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentAssembler = null;
        _connectedPacketHandler = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        DisposeDetection();
        DisposeCurrent();
        _state = ConnectionState.NotStarted;
    }
}
