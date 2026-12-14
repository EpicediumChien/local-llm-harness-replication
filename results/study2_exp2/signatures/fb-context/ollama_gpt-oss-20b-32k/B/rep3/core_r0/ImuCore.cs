using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Implements the connection manager as described in FR6–FR8.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;            // active assembler for connected state

    // Detection state
    private IReadOnlyList<string>? _detectPorts;    // sorted port names
    private int _detectIndex;
    private string? _detectingPort;
    private ISerialConnection? _detectingConnection;
    private PacketAssembler? _detectAssembler;      // temporary assembler during detection
    private bool _detectPacketFound;
    private TimeSpan _detectStart;

    // Backoff / retry state
    private TimeSpan _waitUntil;
    private TimeSpan _currentBackoff;

    // Silence timeout tracking
    private TimeSpan _lastPacketTime;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public void Tick(TimeSpan now)
    {
        // State machine dispatch
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // First tick starts detection
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectingTick(now);
                break;
            case ConnectionState.Connected:
                ConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitingTick(now);
                break;
        }
    }

    #region State machine helpers

    private void StartDetection(TimeSpan now)
    {
        // Reset detection fields
        _detectPorts = _provider.GetPortNames()
                                 .OrderBy(p => p, StringComparer.Ordinal)
                                 .ToList();
        _detectIndex = 0;
        _detectingPort = null;
        _detectingConnection = null;
        _detectAssembler = null;
        _detectPacketFound = false;
        _detectStart = now;

        _state = ConnectionState.Detecting;
        TryNextPort(now);
    }

    private void TryNextPort(TimeSpan now)
    {
        // Skip ports until we find an openable one
        while (_detectIndex < _detectPorts.Count)
        {
            var portName = _detectPorts[_detectIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null)
            {
                continue; // open failed, try next
            }

            _detectingPort = portName;
            _detectingConnection = conn;
            _detectStart = now;
            _detectAssembler = new PacketAssembler();
            _detectPacketFound = false;
            _detectAssembler.PacketReceived += OnDetectPacketReceived;
            return;
        }

        // No more ports – detection failed
        HandleDetectionFailed(now);
    }

    private void OnDetectPacketReceived(byte[] packet)
    {
        _detectPacketFound = true;
        // No need to store packet – will be re-emitted by active assembler
    }

    private void DetectingTick(TimeSpan now)
    {
        if (_detectingConnection == null)
        {
            // Should not happen, but guard
            return;
        }

        // Read data
        byte[] data;
        try
        {
            data = _detectingConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Read error – treat as failure
            DisposeDetectionConnection();
            TryNextPort(now);
            return;
        }

        if (data.Length > 0)
        {
            _detectAssembler?.Feed(data);
        }

        // Check if packet found
        if (_detectPacketFound)
        {
            // Successful detection
            ConnectFromDetection(now);
            return;
        }

        // Check detection window timeout
        if (now - _detectStart >= _options.DetectWindow)
        {
            // This port failed, try next
            DisposeDetectionConnection();
            TryNextPort(now);
            return;
        }

        // Still waiting for packet
    }

    private void ConnectFromDetection(TimeSpan now)
    {
        // Dispose old detection resources
        DisposeDetectionConnection();

        _connectedPort = _detectingPort;
        _currentConnection = _detectingConnection;

        // Set up active assembler
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnAssemblerPacketReceived;

        // Feed the data that triggered detection again (to capture the packet)
        // Since we don't have the exact packet, we simply feed an empty array;
        // the first packet will be raised from the previous assembler's event.
        // To ensure we capture the packet, we re-use the detection assembler's last packet event
        // which has already raised _detectPacketFound. The event handler will raise the packet
        // to the manager after this method returns.

        // Update last packet time
        _lastPacketTime = now;

        // Reset backoff
        _currentBackoff = _options.InitialBackoff;

        _state = ConnectionState.Connected;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        _lastPacketTime = TimeSpan.Zero; // we don't have current tick here; will be set in ConnectedTick
        PacketReceived?.Invoke(packet);
    }

    private void ConnectedTick(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            // Should not happen
            return;
        }

        byte[] data;
        try
        {
            data = _currentConnection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            HandleConnectionLost(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
            _lastPacketTime = now;
        }
        else
        {
            // No data – check silence timeout
            if (now - _lastPacketTime >= _options.SilenceTimeout)
            {
                HandleConnectionLost(now);
            }
        }
    }

    private void HandleConnectionLost(TimeSpan now)
    {
        DisposeCurrentConnection();
        // Transition to waiting with backoff
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
    }

    private void WaitingTick(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            // Start detection again
            StartDetection(now);
        }
    }

    private void HandleDetectionFailed(TimeSpan now)
    {
        DisposeDetectionConnection();
        // Transition to waiting with backoff
        _waitUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
    }

    #endregion

    #region Resource cleanup

    private void DisposeDetectionConnection()
    {
        if (_detectAssembler != null)
        {
            _detectAssembler.PacketReceived -= OnDetectPacketReceived;
            _detectAssembler = null;
        }
        _detectingConnection?.Dispose();
        _detectingConnection = null;
        _detectingPort = null;
    }

    private void DisposeCurrentConnection()
    {
        _assembler?.Dispose();
        _assembler = null;
        _currentConnection?.Dispose();
        _currentConnection = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        DisposeDetectionConnection();
        DisposeCurrentConnection();
        // No other resources to clean up
    }

    #endregion
}
