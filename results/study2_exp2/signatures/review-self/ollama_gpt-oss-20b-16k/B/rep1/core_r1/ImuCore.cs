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
    private TimeSpan _lastPacketTime;
    private TimeSpan _backoff;
    private TimeSpan _waitStart;
    private bool _isDisposed;

    /// <summary>
    /// Creates a new <see cref="ConnectionManager"/> using the given provider and optional options.
    /// </summary>
    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    /// <summary>
    /// Current state of the connection manager.
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// Name of the currently connected port, or <c>null</c> if not connected.
    /// </summary>
    public string? ConnectedPort => _connectedPort;

    /// <summary>
    /// Whether the UI should show a warning about missing live data.
    /// </summary>
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    /// <summary>
    /// Invoked for every valid 11‑byte packet received while connected.
    /// </summary>
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the connection manager’s internal state based on the current monotonic time.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        if (_isDisposed) return;

        // Initialise detection on first tick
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
                    if (!TryDetect(now))
                    {
                        // Detection failed – schedule retry with backoff
                        _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                        _waitStart = now;
                        _state = ConnectionState.WaitingToRetry;
                        changed = true;
                    }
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

    /// <summary>
    /// Attempts to detect an IMU on any available port.
    /// </summary>
    private bool TryDetect(TimeSpan now)
    {
        var ports = _provider.GetPortNames()
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        foreach (var port in ports)
        {
            var conn = _provider.TryOpen(port);
            if (conn == null) continue;

            bool success = false;
            try
            {
                var data = conn.ReadAvailable();
                var tempAssembler = new PacketAssembler();
                byte[]? found = null;
                tempAssembler.PacketReceived += p => found = p;
                tempAssembler.Feed(data);

                if (found != null)
                {
                    // Successful detection
                    _currentConnection = conn;
                    _connectedPort = port;
                    _assembler = new PacketAssembler();
                    _assembler.PacketReceived += p => PacketReceived?.Invoke(p);
                    _assembler.Feed(data);
                    _lastPacketTime = now;
                    _state = ConnectionState.Connected;
                    success = true;
                }
            }
            catch (IOException)
            {
                // Treat as failure – port removed during read
            }
            finally
            {
                if (!success)
                {
                    conn.Dispose();
                }
            }

            if (success) return true;
        }

        return false;
    }

    /// <summary>
    /// Processes incoming data while connected, handling packet forwarding and loss detection.
    /// </summary>
    private void ProcessConnected(TimeSpan now)
    {
        try
        {
            var data = _currentConnection!.ReadAvailable();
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
        catch (IOException)
        {
            LostConnection(now);
        }
    }

    /// <summary>
    /// Handles a lost connection by cleaning up and scheduling a retry.
    /// </summary>
    private void LostConnection(TimeSpan now)
    {
        DisposeCurrentConnection();
        _backoff = _options.InitialBackoff;
        _waitStart = now;
        _state = ConnectionState.WaitingToRetry;
    }

    /// <summary>
    /// Disposes the current serial connection if any.
    /// </summary>
    private void DisposeCurrentConnection()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _assembler = null;
        _connectedPort = null;
    }

    /// <summary>
    /// Disposes resources used by the connection manager.
    /// </summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        DisposeCurrentConnection();
        _isDisposed = true;
    }
}
