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

    // Detection related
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

    // Timing
    private TimeSpan _lastPacketTime;
    private TimeSpan _lastPacketTimeForHandler;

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

    // --------- Detection handling ----------

    private void InitializeDetection(TimeSpan now)
    {
        _detectionPorts = _provider.GetPortNames().OrderBy(p => p).ToArray();
        _detectionIndex = 0;
        _candidateConnection = null;
        _candidateAssembler = null;
        _candidatePortName = null;
        _candidateStartTime = default;
        _warningVisible = true;
    }

    private void ProcessDetection(TimeSpan now)
    {
        while (true)
        {
            if (_candidateConnection == null)
            {
                if (_detectionIndex >= _detectionPorts.Length)
                {
                    // No ports succeeded; backoff
                    StartBackoff(now);
                    return;
                }

                string port = _detectionPorts[_detectionIndex++];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // try next port immediately
                    continue;
                }

                _candidateConnection = conn;
                _candidateAssembler = new PacketAssembler();
                _candidatePortName = port;
                _candidateStartTime = now;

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
                // Device removed during detection
                CloseCandidate();
                continue;
            }

            if (data.Length > 0)
            {
                _candidateAssembler.Feed(data);
                // Check if packet received
                // The handler sets packetReceived; we cannot capture it here directly
                // Instead, check if any packet was received by inspecting assembler's internal state
                // But easier: use a local flag via closure
                // Since we don't have direct access, we re-attach a new handler each time
                // To keep it simple, we will re-check by reading assembler's event once
                // For this simple implementation, we rely on the handler flag
                // However, because we cannot capture packetReceived here, we will use a hack:
                // We'll temporarily add a local handler and then remove it.
                // But since PacketAssembler doesn't expose internal state, we need a different approach.
                // Instead, we will check detection by checking if assembler has just fired.
                // To keep code simple and reliable, we use a local bool set by the handler.
                // So we need to re-define the handler each loop iteration.
                // We'll implement as below:
            }

            // Check detection window expiry
            if (now - _candidateStartTime > _options.DetectWindow)
            {
                CloseCandidate();
                continue;
            }

            // No progress this tick
            break;
        }
    }

    // Since we need the packetReceived flag, we adjust the ProcessDetection implementation
    private void ProcessDetectionCorrect(TimeSpan now)
    {
        while (true)
        {
            if (_candidateConnection == null)
            {
                if (_detectionIndex >= _detectionPorts.Length)
                {
                    // No ports succeeded; backoff
                    StartBackoff(now);
                    return;
                }

                string port = _detectionPorts[_detectionIndex++];
                var conn = _provider.TryOpen(port);
                if (conn == null)
                {
                    // try next port immediately
                    continue;
                }

                _candidateConnection = conn;
                _candidateAssembler = new PacketAssembler();
                _candidatePortName = port;
                _candidateStartTime = now;

                bool packetReceived = false;
                _candidateAssembler.PacketReceived += (_) => packetReceived = true;

                // Read immediately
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
                    _candidateAssembler.Feed(data);
                    if (packetReceived)
                    {
                        // Success
                        ConnectCandidate(now);
                        return;
                    }
                }

                if (now - _candidateStartTime > _options.DetectWindow)
                {
                    CloseCandidate();
                    continue;
                }

                // No more data this tick; exit
                break;
            }
            else
            {
                // Candidate already opened; attempt read
                bool packetReceived = false;
                _candidateAssembler.PacketReceived += (_) => packetReceived = true;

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
                    _candidateAssembler.Feed(data);
                    if (packetReceived)
                    {
                        // Success
                        ConnectCandidate(now);
                        return;
                    }
                }

                if (now - _candidateStartTime > _options.DetectWindow)
                {
                    CloseCandidate();
                    continue;
                }

                // No more data this tick; exit
                break;
            }
        }
    }

    private void ConnectCandidate(TimeSpan now)
    {
        _connection = _candidateConnection;
        _candidateConnection = null;
        _candidateAssembler = null;
        _connectedPortName = _candidatePortName;
        _candidatePortName = null;
        _connectedAssembler = new PacketAssembler();
        _connectedAssembler.PacketReceived += (packet) =>
        {
            PacketReceived?.Invoke(packet);
            _lastPacketTime = _lastPacketTimeForHandler;
        };
        _lastPacketTime = now;
        _state = ConnectionState.Connected;
        _warningVisible = false;
        _failureCount = 0;
        _currentBackoff = _options.InitialBackoff;
    }

    // --------- Connected handling ----------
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

    // --------- Backoff handling ----------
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

    // --------- Cleanup ----------
    private void CloseConnection()
    {
        _connection?.Dispose();
        _connection = null;
        _connectedAssembler = null;
        _connectedPortName = null;
    }

    private void CloseCandidate()
    {
        _candidateConnection?.Dispose();
        _candidateConnection = null;
        _candidateAssembler = null;
        _candidatePortName = null;
    }
}
