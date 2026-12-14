using System;
using System.Collections.Generic;
using System.IO;

namespace Imu.Core;

/// <summary>
/// Manages detection, connection, reconnection and warning state for an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _currentPortName;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private TimeSpan _detectionStart;          // Time when the current detection port was opened
    private string[] _ports = Array.Empty<string>();
    private int _detectionPortIndex;
    private TimeSpan _nextBackoff;
    private TimeSpan? _nextRetryTime;          // When to start next detection attempt
    private TimeSpan _now;                     // Current tick time
    private TimeSpan _lastPacketTime;          // Last time a valid packet was received

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _nextBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _currentPortName : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public void Tick(TimeSpan now)
    {
        _now = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectTick(now);
                break;
            case ConnectionState.Connected:
                ConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitTick(now);
                break;
        }
    }

    public void Dispose()
    {
        CloseCurrentConnection();
        _state = ConnectionState.NotStarted;
    }

    #region Detection and Connection Logic

    private void StartDetection(TimeSpan now)
    {
        // Prepare for detection
        _ports = _provider.GetPortNames()
                          .OrderBy(s => s, StringComparer.Ordinal)
                          .ToArray();
        _detectionPortIndex = 0;
        _state = ConnectionState.Detecting;
        // Immediately attempt detection in the same tick
        DetectTick(now);
    }

    private void DetectTick(TimeSpan now)
    {
        while (true)
        {
            if (_state != ConnectionState.Detecting) return;

            if (_currentConnection == null)
            {
                OpenNextPort(now);
                if (_currentConnection == null) return; // All ports tried, failure handled
            }

            // Try to read from the current port
            try
            {
                var data = _currentConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler?.Feed(data);
                    // If packet triggered connection, state will change in handler
                    if (_state != ConnectionState.Detecting) return;
                }
            }
            catch (IOException)
            {
                // Read error: close this port and try next
                CloseCurrentConnection();
                continue; // loop to open next port
            }

            // Check detection timeout for current port
            if (now - _detectionStart >= _options.DetectWindow)
            {
                CloseCurrentConnection();
                continue; // loop to open next port
            }

            // No packet yet, still within window; exit loop and wait for next Tick
            break;
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        // Read and feed data
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler?.Feed(data);
                // Event handler will update last packet time
            }
        }
        catch (IOException)
        {
            // Connection lost
            FailConnection(now);
            return;
        }

        // Silence timeout check
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            FailConnection(now);
            return;
        }
    }

    private void WaitTick(TimeSpan now)
    {
        if (_nextRetryTime.HasValue && now >= _nextRetryTime.Value)
        {
            // Start detection again
            StartDetection(now);
        }
        // else still waiting
    }

    #endregion

    #region Port Management

    private void OpenNextPort(TimeSpan now)
    {
        while (_detectionPortIndex < _ports.Length)
        {
            string port = _ports[_detectionPortIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null) continue; // open failed, try next

            // Successfully opened
            _currentConnection = conn;
            _currentPortName = port;
            _detectionStart = now;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnPacketReceived;
            return;
        }

        // No more ports: detection failed
        FailDetection(now);
    }

    private void CloseCurrentConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnPacketReceived;
            _assembler = null;
        }
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentPortName = null;
    }

    private void FailDetection(TimeSpan now)
    {
        // Schedule retry
        _nextRetryTime = now + _nextBackoff;
        // Double backoff for next failure
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    private void FailConnection(TimeSpan now)
    {
        // Connection lost while connected
        _nextRetryTime = now + _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
        _state = ConnectionState.WaitingToRetry;
        CloseCurrentConnection();
    }

    #endregion

    #region Packet Handling

    private void OnPacketReceived(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            // Successful detection: transition to Connected
            _state = ConnectionState.Connected;
            _nextBackoff = _options.InitialBackoff; // reset backoff after success
            _lastPacketTime = _now;
            PacketReceived?.Invoke(packet);
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _now;
            PacketReceived?.Invoke(packet);
        }
        // In other states, ignore
    }

    #endregion
}
