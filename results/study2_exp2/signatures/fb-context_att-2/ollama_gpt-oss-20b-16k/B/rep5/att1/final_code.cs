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

    private ConnectionState _state;
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    // Current connection
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _currentAssembler;
    private TimeSpan _lastPacketTime;

    // Detection
    private readonly List<DetectionItem> _detectionItems = new();
    private TimeSpan _detectStart;
    private bool _detectingJustStarted;

    // Backoff / retry
    private TimeSpan _waitingUntil;
    private TimeSpan _backoff;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _backoff = _options.InitialBackoff;
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                TransitionToDetecting(now);
                break;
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

    private void TransitionToDetecting(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectStart = now;
        _detectingJustStarted = true;
        _detectionItems.Clear();
        // Open all ports immediately
        OpenAllPortsForDetection();
    }

    private void OpenAllPortsForDetection()
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var conn = _provider.TryOpen(portName);
            if (conn == null) continue;

            var assembler = new PacketAssembler();
            var item = new DetectionItem(portName, conn, assembler);
            assembler.PacketReceived += () => item.PacketReceived = true;
            _detectionItems.Add(item);
        }
    }

    private void ProcessDetecting(TimeSpan now)
    {
        // Read from all connections
        for (int i = _detectionItems.Count - 1; i >= 0; i--)
        {
            var item = _detectionItems[i];
            try
            {
                var data = item.Connection.ReadAvailable();
                if (data.Length > 0)
                {
                    item.Assembler.Feed(data);
                }
            }
            catch (IOException)
            {
                DisposeDetectionItem(item);
                _detectionItems.RemoveAt(i);
            }
        }

        // Check for success
        foreach (var item in _detectionItems)
        {
            if (item.PacketReceived)
            {
                ConnectTo(item);
                return;
            }
        }

        // Check detection window
        if (now - _detectStart >= _options.DetectWindow)
        {
            // No success -> backoff and retry
            TransitionToWaiting(now);
        }
    }

    private void ConnectTo(DetectionItem item)
    {
        // Dispose other detection items
        foreach (var other in _detectionItems)
        {
            if (other != item) DisposeDetectionItem(other);
        }
        _detectionItems.Clear();

        _currentConnection = item.Connection;
        _currentAssembler = item.Assembler;
        _connectedPort = item.PortName;
        _lastPacketTime = TimeSpan.Zero; // will be set on first packet
        _currentAssembler.PacketReceived += OnPacketReceived;
        _state = ConnectionState.Connected;
        _backoff = _options.InitialBackoff; // reset backoff after success
    }

    private void OnPacketReceived()
    {
        _lastPacketTime = _currentTick;
        PacketReceived?.Invoke(_currentAssembler!.GetLastPacket());
    }

    private TimeSpan _currentTick = TimeSpan.Zero;
    private void ProcessConnected(TimeSpan now)
    {
        _currentTick = now;
        // Read data
        try
        {
            var data = _currentConnection!.ReadAvailable();
            if (data.Length > 0)
            {
                _currentAssembler!.Feed(data);
            }
        }
        catch (IOException)
        {
            TransitionToWaiting(now);
            return;
        }

        // Silence detection
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            TransitionToWaiting(now);
        }
    }

    private void ProcessWaiting(TimeSpan now)
    {
        if (now >= _waitingUntil)
        {
            // Retry detection
            TransitionToDetecting(now);
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _waitingUntil = now + _backoff;
        _backoff = _backoff < _options.MaxBackoff ? _backoff * 2 : _options.MaxBackoff;

        // Clean up
        if (_currentConnection != null)
        {
            _currentAssembler!.PacketReceived -= OnPacketReceived;
            _currentConnection.Dispose();
            _currentConnection = null;
            _currentAssembler = null;
        }
        _connectedPort = null;
        _lastPacketTime = TimeSpan.Zero;
        _detectionItems.Clear();
    }

    private void DisposeDetectionItem(DetectionItem item)
    {
        item.Assembler.PacketReceived -= () => item.PacketReceived = true;
        item.Connection.Dispose();
    }

    public void Dispose()
    {
        if (_currentConnection != null)
        {
            _currentAssembler!.PacketReceived -= OnPacketReceived;
            _currentConnection.Dispose();
            _currentConnection = null;
            _currentAssembler = null;
        }
        foreach (var item in _detectionItems)
        {
            item.Assembler.PacketReceived -= () => item.PacketReceived = true;
            item.Connection.Dispose();
        }
        _detectionItems.Clear();
        _state = ConnectionState.NotStarted;
    }

    private sealed class DetectionItem
    {
        public string PortName { get; }
        public ISerialConnection Connection { get; }
        public PacketAssembler Assembler { get; }
        public bool PacketReceived { get; set; }

        public DetectionItem(string portName, ISerialConnection conn, PacketAssembler assembler)
        {
            PortName = portName;
            Connection = conn;
            Assembler = assembler;
            PacketReceived = false;
        }
    }
}
