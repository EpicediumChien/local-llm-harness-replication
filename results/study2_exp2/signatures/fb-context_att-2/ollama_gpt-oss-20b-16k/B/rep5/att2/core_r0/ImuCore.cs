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

    private readonly List<string> _sortedPorts;
    private int _portIndex;

    private TimeSpan? _detectStart;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private string? _currentPortTrying;

    private TimeSpan _backoff;
    private TimeSpan? _backoffEnd;

    private DateTime? _lastPacketTime;
    private bool _disposed;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _sortedPorts = new List<string>(_provider.GetPortNames());
        _sortedPorts.Sort(StringComparer.Ordinal);
        _portIndex = 0;
        State = ConnectionState.NotStarted;
        ConnectedPort = null;
        IsWarningVisible = true;
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State { get; private set; }
    public string? ConnectedPort { get; private set; }
    public bool IsWarningVisible { get; private set; }
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (_disposed) return;

        switch (State)
        {
            case ConnectionState.NotStarted:
                // Start detection immediately
                State = ConnectionState.Detecting;
                // fall through to Detecting logic
                goto case ConnectionState.Detecting;

            case ConnectionState.Detecting:
                HandleDetecting(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
                {
                    // Backoff elapsed, start detection
                    State = ConnectionState.Detecting;
                    _backoffEnd = null;
                    _detectStart = null;
                    _portIndex = 0;
                    _currentConnection?.Dispose();
                    _currentConnection = null;
                    _assembler?.Dispose();
                    _assembler = null;
                    ConnectedPort = null;
                    IsWarningVisible = true;
                    // fall through to Detecting logic
                    goto case ConnectionState.Detecting;
                }
                break;
        }
    }

    private void HandleDetecting(TimeSpan now)
    {
        // Initialize detection start time
        if (!_detectStart.HasValue)
            _detectStart = now;

        // Loop until we either connect or run out of ports
        while (true)
        {
            // Ensure we have a connection
            if (_currentConnection == null)
            {
                if (_portIndex >= _sortedPorts.Count)
                {
                    // No more ports: detection failed
                    TransitionToWaiting(now);
                    return;
                }

                string portName = _sortedPorts[_portIndex++];
                var conn = _provider.TryOpen(portName);
                if (conn == null)
                {
                    // Failed to open, try next port immediately
                    continue;
                }

                // Successful open
                _currentConnection = conn;
                _currentPortTrying = portName;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnPacketDuringDetect;
                // Do not set last packet time yet
            }

            // Read from current connection
            byte[] data;
            try
            {
                data = _currentConnection.ReadAvailable();
            }
            catch (IOException)
            {
                // Connection lost while detecting
                DisposeCurrent();
                continue; // try next port
            }

            if (data.Length > 0)
            {
                _assembler?.Feed(data);
                // If we connected in OnPacketDuringDetect, State will be Connected
                if (State == ConnectionState.Connected)
                {
                    // Connected, keep same assembler for further packets
                    _assembler.PacketReceived -= OnPacketDuringDetect;
                    _assembler.PacketReceived += OnPacketDuringConnect;
                    _lastPacketTime = now;
                    return;
                }
            }

            // Check detection window expiration
            if (now - _detectStart.Value >= _options.DetectWindow)
            {
                // Timeout, move to next port
                DisposeCurrent();
                continue;
            }

            // No packet yet, no timeout: exit to wait for next tick
            return;
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_currentConnection == null || _assembler == null)
        {
            // Should not happen, but treat as loss
            TransitionToWaiting(now);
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
            TransitionToWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler.Feed(data);
            // OnPacketDuringConnect updates _lastPacketTime and raises event
        }

        // Silence detection
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
        {
            // Silence, treat as loss
            TransitionToWaiting(now);
            return;
        }

        // Still connected and receiving
        IsWarningVisible = false;
    }

    private void OnPacketDuringDetect(byte[] packet)
    {
        // First valid packet during detection: we are connected
        State = ConnectionState.Connected;
        ConnectedPort = _currentPortTrying;
        IsWarningVisible = false;
        // Raise packet to external listeners
        PacketReceived?.Invoke(packet);
        // Update last packet time
        _lastPacketTime = DateTime.UtcNow; // use DateTime for internal tracking, but not exposed
    }

    private void OnPacketDuringConnect(byte[] packet)
    {
        // Valid packet while connected
        _lastPacketTime = DateTime.UtcNow;
        PacketReceived?.Invoke(packet);
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        // Dispose current resources
        DisposeCurrent();

        State = ConnectionState.WaitingToRetry;
        IsWarningVisible = true;
        ConnectedPort = null;
        // Set backoff
        _backoffEnd = now + _backoff;
        _backoff = TimeSpan.Min(_backoff * 2, _options.MaxBackoff);
        // Reset detection start for next cycle
        _detectStart = null;
        _portIndex = 0;
    }

    private void DisposeCurrent()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _assembler?.Dispose();
        _assembler = null;
        _currentPortTrying = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeCurrent();
        _assembler?.Dispose();
    }
}
