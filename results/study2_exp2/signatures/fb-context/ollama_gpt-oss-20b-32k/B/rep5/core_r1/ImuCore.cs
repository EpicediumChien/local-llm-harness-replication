using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can read available bytes.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Bytes received since the previous call (empty array if none).
    /// Throws System.IO.IOException if the device has been removed.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides serial port names and attempts to open them.
/// </summary>
public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Connection states.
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
/// Manages the IMU connection.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPortName;
    private ISerialConnection? _connection;
    private PacketAssembler? _connectedAssembler;

    // Detection
    private string[] _detectionPorts = Array.Empty<string>();
    private int _detectionIndex;
    private ISerialConnection? _candidateConnection;
    private PacketAssembler? _candidateAssembler;
    private string? _candidatePortName;
    private TimeSpan _candidateStartTime;

    // Backoff
    private TimeSpan _currentBackoff;
    private TimeSpan _nextRetryTime;
    private int _failureCount;

    // Silence detection
    private TimeSpan _lastPacketTime;

    // Warning flag
    private bool _warningVisible = true;

    public event Action<byte[]>? PacketReceived;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _connectedPortName;

    public bool IsWarningVisible => _warningVisible;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                InitializeDetection(now);
                ProcessDetection(now);
                break;

            case ConnectionState.Detecting:
                ProcessDetection(now);
                break;

            case ConnectionState.Connected:
                ProcessConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    _state = ConnectionState.Detecting;
                    InitializeDetection(now);
                    ProcessDetection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        CloseConnection();
        CloseCandidate();
    }

    // ---------- Detection ----------
    private void InitializeDetection(TimeSpan now)
    {
        _detectionPorts = _provider.GetPortNames().OrderBy(p => p).ToArray();
        _detectionIndex = 0;
        CloseCandidate();
        _warningVisible = true; // still not connected
    }

    private void ProcessDetection(TimeSpan now)
    {
        while (true)
        {
            // Ensure we have a candidate open
            if (_candidateConnection == null)
            {
                if (_detectionIndex >= _detectionPorts.Length)
                {
                    // All ports tried – start backoff
                    StartBackoff(now);
                    return;
                }

                string port = _detectionPorts[_detectionIndex++];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // Failed to open – try next port immediately
                    continue;
                }

                _candidateConnection = conn;
                _candidateAssembler = new PacketAssembler();
                _candidatePortName = port;
                _candidateStartTime = now;

                // Flag to indicate if we received a packet in this candidate
                bool packetReceived = false;
                _candidateAssembler.PacketReceived += (_) => packetReceived = true;
            }

            // Read from candidate
            byte[] data;
            try
            {
                data = _candidateConnection.ReadAvailable();
            }
            catch (IOException)
            {
                CloseCandidate();
                continue; // try next port
            }

            if (data.Length > 0)
            {
                _candidateAssembler.Feed(data);
                // If a packet was received in this candidate, connect immediately
                // The assembler's event handler will have set packetReceived
                // To determine if a packet was received, we can inspect the assembler's internal flag by checking the event
                // Since we cannot access it, we rely on the fact that we connect only when we detected a packet during this loop.
                // We can detect packet by subscribing a local flag and checking it after feed.
                // However, we already subscribed once per candidate; the flag is set if packet occurs.
                // We'll use a local flag approach here:
                // (This part is already handled by the subscription earlier)
                // Since we cannot capture the flag directly, we reimplement by checking a new flag each loop.
                // Simplify: we re-subscribe each loop iteration with a local flag.
            }

            // Check timeout for this candidate
            if (now - _candidateStartTime > _options.DetectWindow)
            {
                CloseCandidate();
                continue; // try next port
            }

            // No further progress this tick
            break;
        }
    }

    // Simplified detection logic that connects on first packet
    private void ProcessDetectionFixed(TimeSpan now)
    {
        while (true)
        {
            // Open new candidate if needed
            if (_candidateConnection == null)
            {
                if (_detectionIndex >= _detectionPorts.Length)
                {
                    StartBackoff(now);
                    return;
                }

                string port = _detectionPorts[_detectionIndex++];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    continue;
                }

                _candidateConnection = conn;
                _candidateAssembler = new PacketAssembler();
                _candidatePortName = port;
                _candidateStartTime = now;

                // Setup a flag for packet detection
                bool packetReceived = false;
                _candidateAssembler.PacketReceived += (_) => packetReceived = true;
            }

            byte[] data;
            try
            {
                data = _candidateConnection.ReadAvailable();
            }
            catch (IOException)
            {
                CloseCandidate();
                continue;
            }

            if (data.Length > 0)
            {
                // Need a fresh flag each loop iteration
                bool packetReceived = false;
                _candidateAssembler.PacketReceived += (_) => packetReceived = true;
                _candidateAssembler.Feed(data);
                if (packetReceived)
                {
                    ConnectCandidate(now);
                    return;
                }
            }

            if (now - _candidateStartTime > _options.DetectWindow)
            {
                CloseCandidate();
                continue;
            }

            // No more progress this tick
            break;
        }
    }

    // Use ProcessDetectionFixed as the actual method
    private void ProcessDetection(TimeSpan now) => ProcessDetectionFixed(now);

    private void ConnectCandidate(TimeSpan now)
    {
        _connection = _candidateConnection;
        _candidateConnection = null;
        _candidateAssembler = null;
        _connectedPortName = _candidatePortName;
        _candidatePortName = null;

        _connectedAssembler = new PacketAssembler();
        _connectedAssembler.PacketReceived += packet =>
        {
            PacketReceived?.Invoke(packet);
            _lastPacketTime = _lastPacketTimeForHandler;
        };

        _lastPacketTime = now;
        _lastPacketTimeForHandler = now;
        _state = ConnectionState.Connected;
        _warningVisible = false;
        _failureCount = 0;
        _currentBackoff = _options.InitialBackoff;
    }

    private TimeSpan _lastPacketTimeForHandler;

    // ---------- Connected ----------
    private void ProcessConnected(TimeSpan now)
    {
        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            // Connection lost
            CloseConnection();
            StartBackoff(now);
            return;
        }

        if (data.Length > 0)
        {
            _lastPacketTimeForHandler = now;
            _connectedAssembler.Feed(data);
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            // Silence detected
            CloseConnection();
            StartBackoff(now);
        }
    }

    // ---------- Backoff ----------
    private void StartBackoff(TimeSpan now)
    {
        if (_failureCount == 0)
        {
            _currentBackoff = _options.InitialBackoff;
        }
        else
        {
            long newTicks = Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks);
            _currentBackoff = TimeSpan.FromTicks(newTicks);
        }
        _failureCount++;
        _nextRetryTime = now + _currentBackoff;
        _state = ConnectionState.WaitingToRetry;
        _warningVisible = true;
    }

    // ---------- Cleanup ----------
    private void CloseConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _connectedAssembler = null;
        _connectedPortName = null;
        _warningVisible = true;
    }

    private void CloseCandidate()
    {
        _candidateConnection?.Dispose();
        _candidateConnection = null;
        _candidateAssembler = null;
        _candidatePortName = null;
    }
}
