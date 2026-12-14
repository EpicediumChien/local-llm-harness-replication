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

    private TimeSpan? _lastPacketTime;
    private bool _disposed;
    private TimeSpan _currentNow; // value of now from the last Tick call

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

        _currentNow = now;

        switch (State)
        {
            case ConnectionState.NotStarted:
                State = ConnectionState.Detecting;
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
                    // Backoff elapsed, start detection again
                    _backoffEnd = null;
                    _detectStart = null;
                    _portIndex = 0;
                    DisposeCurrent();
                    State = ConnectionState.Detecting;
                    IsWarningVisible = true;
                    ConnectedPort = null;
                    _lastPacketTime = null;
                    goto case ConnectionState.Detecting;
                }
                break;
        }
    }

    private void HandleDetecting(TimeSpan now)
    {
        // Start detection window if not already started
        if (!_detectStart.HasValue)
            _detectStart = now;

        while (true)
        {
            // Ensure we have an open connection
            if (_currentConnection == null)
            {
                if (_portIndex >= _sortedPorts.Count)
                {
                    // No more ports to try, detection failed
                    TransitionToWaiting(now);
                    return;
                }

                string portName = _sortedPorts[_portIndex++];
                var conn = _provider.TryOpen(portName);
                if (conn == null)
                {
                    // Open failed, try next port immediately
                    continue;
                }

                // Successful open
                _currentConnection = conn;
                _currentPortTrying = portName;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnPacketDuringDetect;
            }

            // Read data from current connection
            byte[] data;
            try
            {
                data = _currentConnection.ReadAvailable();
            }
            catch (IOException)
            {
                // Connection lost while detecting, try next port
                DisposeCurrent();
                continue;
            }

            if (data.Length > 0)
            {
                _assembler?.Feed(data);
                // If a packet was received, OnPacketDuringDetect will have switched state
                if (State == ConnectionState.Connected)
                {
                    // Keep assembler for future packets
                    _assembler.PacketReceived -= OnPacketDuringDetect;
                    _assembler.PacketReceived += OnPacketDuringConnect;
                    _lastPacketTime = _currentNow;
                    return;
                }
            }

            // Check if detection window has expired
            if (_detectStart.HasValue && now - _detectStart.Value >= _options.DetectWindow)
            {
                // Timeout for this port, try next
                DisposeCurrent();
                continue;
            }

            // Still waiting for packets; exit to be called again on next Tick
            return;
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_currentConnection == null || _assembler == null)
        {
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
            TransitionToWaiting(now);
            return;
        }

        if (data.Length > 0)
        {
            _assembler.Feed(data);
            // OnPacketDuringConnect will update _lastPacketTime
        }

        // Silence detection
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value >= _options.SilenceTimeout)
        {
            TransitionToWaiting(now);
            return;
        }

        // Still connected
        IsWarningVisible = false;
    }

    private void OnPacketDuringDetect(byte[] packet)
    {
        // First valid packet during detection: we are connected
        State = ConnectionState.Connected;
        ConnectedPort = _currentPortTrying;
        IsWarningVisible = false;

        PacketReceived?.Invoke(packet);
        _lastPacketTime = _currentNow;
    }

    private void OnPacketDuringConnect(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketTime = _currentNow;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        DisposeCurrent();

        State = ConnectionState.WaitingToRetry;
        IsWarningVisible = true;
        ConnectedPort = null;
        _lastPacketTime = null;

        _backoffEnd = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void DisposeCurrent()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _assembler = null;
        _currentPortTrying = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisposeCurrent();
    }
}
