using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Interface for a serial connection that can read available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes currently available. Returns an empty array if none.
    /// Throws <see cref="IOException"/> if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Interface for providing serial port names and opening connections.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the list of available serial port names.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open a port at 9600 baud. Returns <c>null</c> if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// State of the connection manager.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options for the connection manager.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Connection manager that discovers and maintains a live IMU connection.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private ISerialConnection? _detectionCandidate;
    private string? _detectionCandidatePortName;
    private PacketAssembler? _detectionAssembler;
    private PacketAssembler? _connectedAssembler;
    private TimeSpan? _detectionStart;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _backoffDuration;
    private TimeSpan _nextRetryTime;
    private int _detectionIndex;
    private string[] _detectionPorts = Array.Empty<string>();
    private Action<byte[]>? _detectionHandler;
    private TimeSpan _currentTickTime; // Time of current tick, used for packet timestamping

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the state machine based on the current monotonic time.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _currentTickTime = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                // Start detection immediately and evaluate it in the same tick
                StartDetection(now);
                Detect(now);
                break;

            case ConnectionState.Detecting:
                Detect(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    /// <summary>
    /// Dispose resources.
    /// </summary>
    public void Dispose()
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _detectionCandidate?.Dispose();
        _detectionCandidate = null;
        _connectedAssembler?.PacketReceived -= ConnectedPacketHandler;
        _connectedAssembler = null;
    }

    private void StartDetection(TimeSpan now)
    {
        _detectionPorts = _provider.GetPortNames()
                                   .OrderBy(p => p, StringComparer.Ordinal)
                                   .ToArray();
        _detectionIndex = 0;
        _detectionCandidate = null;
        _detectionCandidatePortName = null;
        _detectionAssembler = new PacketAssembler();
        _detectionHandler = CreateDetectionHandler(now);
        _detectionAssembler.PacketReceived += _detectionHandler;
        _state = ConnectionState.Detecting;
        _detectionStart = null; // reset start time for each detection run
    }

    private void Detect(TimeSpan now)
    {
        // If a candidate is already selected, try to read and feed.
        if (_detectionCandidate != null)
        {
            try
            {
                var data = _detectionCandidate.ReadAvailable();
                if (data.Length > 0)
                {
                    _detectionAssembler.Feed(data);
                    // If packet received, handler will set state to Connected
                    if (_state == ConnectionState.Connected) return;
                }
            }
            catch (IOException)
            {
                _detectionCandidate.Dispose();
                _detectionCandidate = null;
                _detectionCandidatePortName = null;
            }

            // Check if detection window elapsed
            if (_detectionStart.HasValue && now - _detectionStart.Value > _options.DetectWindow)
            {
                _detectionCandidate.Dispose();
                _detectionCandidate = null;
                _detectionCandidatePortName = null;
                _detectionStart = null;
            }
        }

        // If no candidate, try to open next port
        while (_detectionCandidate == null && _detectionIndex < _detectionPorts.Length)
        {
            var portName = _detectionPorts[_detectionIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null) continue;

            _detectionCandidate = conn;
            _detectionCandidatePortName = portName;
            _detectionStart = now;

            try
            {
                var data = conn.ReadAvailable();
                if (data.Length > 0)
                {
                    _detectionAssembler.Feed(data);
                    if (_state == ConnectionState.Connected) return;
                }
            }
            catch (IOException)
            {
                conn.Dispose();
                _detectionCandidate = null;
                _detectionCandidatePortName = null;
                continue;
            }
        }

        // If still no candidate after exhausting ports, backoff and wait
        if (_detectionCandidate == null && _detectionIndex >= _detectionPorts.Length)
        {
            _state = ConnectionState.WaitingToRetry;
            if (_backoffDuration == default)
                _backoffDuration = _options.InitialBackoff;
            _nextRetryTime = now + _backoffDuration;
            _backoffDuration = TimeSpan.FromTicks(Math.Min(_backoffDuration.Ticks * 2, _options.MaxBackoff.Ticks));
        }
    }

    private void HandleConnected(TimeSpan now)
    {
        // Read available data
        try
        {
            var data = _currentConnection!.ReadAvailable();
            if (data.Length > 0)
            {
                _connectedAssembler!.Feed(data);
                // lastPacketTime updated by packet handler
            }
        }
        catch (IOException)
        {
            Disconnect(now);
            return;
        }

        // Check silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            Disconnect(now);
        }
    }

    private void Disconnect(TimeSpan now)
    {
        _currentConnection?.Dispose();
        _currentConnection = null;
        _connectedAssembler?.PacketReceived -= ConnectedPacketHandler;
        _connectedAssembler = null;
        _connectedPort = null;
        _lastPacketTime = null;

        _detectionCandidate?.Dispose();
        _detectionCandidate = null;
        _detectionCandidatePortName = null;
        _detectionStart = null;

        _state = ConnectionState.WaitingToRetry;
        if (_backoffDuration == default)
            _backoffDuration = _options.InitialBackoff;
        _nextRetryTime = now + _backoffDuration;
        _backoffDuration = TimeSpan.FromTicks(Math.Min(_backoffDuration.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private Action<byte[]> CreateDetectionHandler(TimeSpan startTime)
    {
        return packet =>
        {
            // Transition to Connected
            _state = ConnectionState.Connected;
            _connectedPort = _detectionCandidatePortName;
            _currentConnection = _detectionCandidate;
            _detectionCandidate = null;
            _detectionCandidatePortName = null;

            // Setup packet handler for connected state
            _connectedAssembler = new PacketAssembler();
            _connectedAssembler.PacketReceived += ConnectedPacketHandler;

            // Emit the packet that triggered connection
            PacketReceived?.Invoke(packet);
            _lastPacketTime = _currentTickTime;

            // Clean up detection assembler
            if (_detectionAssembler != null && _detectionHandler != null)
                _detectionAssembler.PacketReceived -= _detectionHandler;
        };
    }

    private void ConnectedPacketHandler(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
        _lastPacketTime = _currentTickTime;
    }
}
