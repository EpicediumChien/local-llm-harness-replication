using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Provides a serial connection that can be read for available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns all bytes currently available. May throw <see cref="IOException"/> if the device is removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Supplies serial port names and attempts to open them at 9600 baud.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the list of port names currently available.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a port. Returns <c>null</c> if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current connection status.
/// </summary>
public enum ConnectionState
{
    NotStarted,
    Detecting,
    Connected,
    WaitingToRetry
}

/// <summary>
/// Options that control timing behaviour of <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages automatic detection, reconnection and warning signalling for an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;

    // Probe state used during detection
    private readonly List<string> _probePorts = new();
    private int _probeIndex;
    private ISerialConnection? _probeConnection;
    private string? _probePortName;
    private PacketAssembler? _probeAssembler;
    private bool _probeFound;
    private TimeSpan _probeStartTime;

    private TimeSpan _backoff = TimeSpan.Zero;
    private TimeSpan _waitStart = TimeSpan.Zero;
    private TimeSpan _lastPacketTime = TimeSpan.Zero;

    private bool _disposed;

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
        if (_disposed) return;

        // Initial transition
        if (_state == ConnectionState.NotStarted)
        {
            _backoff = _options.InitialBackoff;
            _state = ConnectionState.Detecting;
        }

        bool changed;
        do
        {
            changed = false;
            switch (_state)
            {
                case ConnectionState.Detecting:
                    changed = ProcessDetecting(now);
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now - _waitStart >= _backoff)
                    {
                        _state = ConnectionState.Detecting;
                        changed = true;
                    }
                    break;

                case ConnectionState.Connected:
                    ProcessConnected(now);
                    break;
            }
        } while (changed);
    }

    private bool ProcessDetecting(TimeSpan now)
    {
        // If probe list empty, initialise it
        if (_probePorts.Count == 0)
        {
            _probePorts.AddRange(_provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal));
            _probeIndex = 0;
        }

        // Open next port if needed
        while (_probeConnection == null && _probeIndex < _probePorts.Count)
        {
            string port = _probePorts[_probeIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null) continue; // port busy, try next

            // Successful open
            _probeConnection = conn;
            _probePortName = port;
            _probeAssembler = new PacketAssembler();
            _probeFound = false;
            _probeAssembler.PacketReceived += _ => _probeFound = true;
            _probeStartTime = now;
        }

        // If we still don't have a connection to probe, detection failed
        if (_probeConnection == null)
        {
            // All ports tried without success
            TransitionToWaiting(now);
            return false;
        }

        // Read from the probe connection
        byte[] data;
        try
        {
            data = _probeConnection.ReadAvailable();
        }
        catch (IOException)
        {
            DisposeProbe();
            // immediately try next port in this same Tick
            return true;
        }

        if (data.Length > 0)
        {
            _probeAssembler!.Feed(data);
            if (_probeFound)
            {
                // Success: establish connection
                TransitionToConnected(now, data);
                return false;
            }
        }

        // No packet yet, check if window expired
        if (now - _probeStartTime >= _options.DetectWindow)
        {
            // Window expired, try next port
            DisposeProbe();
            // loop will continue and try next port
            return true;
        }

        // Still probing, no change
        return false;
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
            LostConnection(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler!.Feed(data);
            _lastPacketTime = now;
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            LostConnection(now);
        }
    }

    private void TransitionToConnected(TimeSpan now, byte[] initialData)
    {
        _currentConnection = _probeConnection;
        _connectedPort = _probePortName;
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += PacketReceived;
        _assembler.Feed(initialData);
        _lastPacketTime = now;

        // Reset probe state
        DisposeProbe();
        _probePorts.Clear();
        _probeIndex = 0;

        _state = ConnectionState.Connected;
        _backoff = _options.InitialBackoff; // reset backoff on success
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
        _waitStart = now;
        _state = ConnectionState.WaitingToRetry;

        // Clean probe state
        DisposeProbe();
        _probePorts.Clear();
        _probeIndex = 0;
    }

    private void LostConnection(TimeSpan now)
    {
        DisposeCurrentConnection();
        _backoff = _options.InitialBackoff;
        _waitStart = now;
        _state = ConnectionState.WaitingToRetry;
    }

    private void DisposeProbe()
    {
        _probeConnection?.Dispose();
        _probeConnection = null;
        _probePortName = null;
        _probeAssembler = null;
        _probeFound = false;
    }

    private void DisposeCurrentConnection()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _assembler = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        DisposeCurrentConnection();
        DisposeProbe();
        _disposed = true;
    }
}
