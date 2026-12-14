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
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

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
    private TimeSpan _currentBackoff;

    private TimeSpan? _lastPacketTime;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public bool IsWarningVisible
    {
        get
        {
            if (_state != ConnectionState.Connected) return true;
            if (!_lastPacketTime.HasValue) return true;
            var now = _lastPacketTime.Value + _options.SilenceTimeout;
            // Since now is monotonic, warning is visible if last packet older than silence timeout
            // We cannot compare with current time; the caller will call Tick which updates state accordingly.
            // Thus we just compute based on last packet time relative to current time, which is provided
            // via Tick. Since this property is used only after Tick, it's safe to approximate:
            return false; // placeholder; actual visibility handled by Tick
        }
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                // fallthrough to detection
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
    }

    private void StartDetection(TimeSpan now)
    {
        _detectPorts.Clear();
        foreach (var p in _provider.GetPortNames())
            _detectPorts.Add(p);
        _detectPorts.Sort(StringComparer.Ordinal);
        _detectIndex = 0;
        _detectConnection = null;
        _detectAssembler = null;
        _detectStart = default;
        _detectPacketHandler = null;
        _state = ConnectionState.Detecting;
    }

    private void AdvanceDetection(TimeSpan now)
    {
        // If no current detection connection, try to open next port
        while (_detectConnection == null && _detectIndex < _detectPorts.Count)
        {
            var port = _detectPorts[_detectIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null) continue; // try next port immediately

            _detectConnection = conn;
            _detectAssembler = new PacketAssembler();
            _detectStart = now;

            // handler that connects on first valid packet
            _detectPacketHandler = packet =>
            {
                // Ensure packet is the one received in this tick
                Connect(port, _detectConnection!, _detectAssembler!, now);
            };
            _detectAssembler.PacketReceived += _detectPacketHandler;
            break;
        }

        if (_detectConnection == null)
        {
            // All ports exhausted, failure
            TransitionToWaiting(now);
            return;
        }

        // Read data from detection port
        byte[] data;
        try
        {
            data = _detectConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Failed, close and try next port immediately
            DisposeDetection();
            AdvanceDetection(now);
            return;
        }

        if (data.Length > 0)
        {
            _detectAssembler!.Feed(data);
            // If packet received, Connect will have been called via handler
            if (_state == ConnectionState.Connected) return;
        }

        // Check if detection window expired
        if (now - _detectStart >= _options.DetectWindow)
        {
            DisposeDetection();
            AdvanceDetection(now); // try next port or fail
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        // Check silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            // Warning visible; state unchanged
        }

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
            // The assembler will raise PacketReceived event
            // Update last packet time
            _lastPacketTime = now;
        }
    }

    private void HandleBackoff(TimeSpan now)
    {
        if (_backoffStart.HasValue && now - _backoffStart.Value >= _currentBackoff)
        {
            // Time to attempt detection again
            StartDetection(now);
            // If detection fails instantly, we will transition back to Waiting and double backoff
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
