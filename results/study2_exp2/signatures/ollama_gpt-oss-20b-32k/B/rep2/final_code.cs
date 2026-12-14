using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options for <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Represents a serial connection that can read available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Returns the bytes that have been received since the last call.
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides a list of serial port names and can attempt to open them.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    /// <summary>
    /// Attempts to open the specified port at 9600 baud.
    /// Returns null if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Manages detection, connection, reconnection, and warning logic for an IMU.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private ISerialConnection? _currentConnection;
    private string? _currentPortName;
    private TimeSpan _currentBackoff;
    private TimeSpan? _backoffStart;
    private TimeSpan _detectionStart;
    private List<string>? _detectPorts;
    private int _detectIndex;
    private readonly PacketAssembler _assembler = new PacketAssembler();
    private readonly List<byte[]> _packetBuffer = new List<byte[]>();
    private TimeSpan _lastPacketTime;
    private bool _hasFailedAtLeastOnce; // Tracks consecutive failures for backoff doubling

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
        _assembler.PacketReceived += pkt => _packetBuffer.Add(pkt);
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _currentPortName : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (now < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(now));

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                ResetDetection(now);
                ProcessDetect(now);
                break;

            case ConnectionState.Detecting:
                ProcessDetect(now);
                break;

            case ConnectionState.Connected:
                ProcessConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                ProcessWaiting(now);
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
    }

    #region Private helpers

    private void ResetDetection(TimeSpan now)
    {
        _detectPorts = null; // will be lazily populated
        _detectIndex = 0;
        _currentPortName = null;
        _detectionStart = now;
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentPortName = null;
        _detectPorts = null;
        _detectIndex = 0;
        _state = ConnectionState.WaitingToRetry;
        _backoffStart = now;

        if (_hasFailedAtLeastOnce)
        {
            // Double backoff, capped at MaxBackoff
            long newTicks = _currentBackoff.Ticks * 2;
            long maxTicks = _options.MaxBackoff.Ticks;
            _currentBackoff = TimeSpan.FromTicks(newTicks > maxTicks ? maxTicks : newTicks);
        }
        else
        {
            // First failure; keep backoff at InitialBackoff
            _hasFailedAtLeastOnce = true;
        }
    }

    private void ProcessDetect(TimeSpan now)
    {
        // Initialize detection list lazily.
        if (_detectPorts == null)
        {
            _detectPorts = _provider.GetPortNames()
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        // If no connection yet, try to open next port.
        if (_currentConnection == null)
        {
            if (_detectIndex >= _detectPorts.Count)
            {
                // No more ports; start waiting.
                TransitionToWaiting(now);
                return;
            }

            string port = _detectPorts[_detectIndex];
            var conn = _provider.TryOpen(port);
            if (conn == null)
            {
                // Failed to open; try next port in same tick.
                _detectIndex++;
                ProcessDetect(now);
                return;
            }

            // Successfully opened a port.
            _currentConnection = conn;
            _currentPortName = port;
            _detectionStart = now;
            _packetBuffer.Clear();
        }

        // Read from current connection.
        try
        {
            var bytes = _currentConnection.ReadAvailable();
            _assembler.Feed(bytes);
        }
        catch (IOException)
        {
            // Read error during detection; treat as failure.
            _currentConnection.Dispose();
            _currentConnection = null;
            _detectIndex++;
            ProcessDetect(now);
            return;
        }

        if (_packetBuffer.Count > 0)
        {
            // Packet received; connection established.
            _state = ConnectionState.Connected;
            _currentBackoff = _options.InitialBackoff;
            _backoffStart = null;
            _detectPorts = null;
            _detectIndex = 0;
            _lastPacketTime = now;
            _hasFailedAtLeastOnce = false; // reset failure counter on success
            // Packet event will be raised in next Connected Tick.
            return;
        }

        // No packet yet; check detection window.
        if (now - _detectionStart >= _options.DetectWindow)
        {
            // Timeout; close and try next port.
            _currentConnection.Dispose();
            _currentConnection = null;
            _detectIndex++;
            ProcessDetect(now);
            return;
        }
        // Still within window; wait for next Tick.
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        _packetBuffer.Clear();
        try
        {
            var bytes = _currentConnection.ReadAvailable();
            _assembler.Feed(bytes);
        }
        catch (IOException)
        {
            TransitionToWaiting(now);
            return;
        }

        if (_packetBuffer.Count > 0)
        {
            _lastPacketTime = now;
            foreach (var pkt in _packetBuffer)
                PacketReceived?.Invoke(pkt);
        }

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            TransitionToWaiting(now);
        }
    }

    private void ProcessWaiting(TimeSpan now)
    {
        if (!_backoffStart.HasValue) return;
        if (now - _backoffStart >= _currentBackoff)
        {
            ResetDetection(now);
            _state = ConnectionState.Detecting;
            ProcessDetect(now);
        }
    }

    #endregion
}
