using System;
using System.Collections.Generic;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Manages detection, connection, and reconnection logic for an IMU over a serial port.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Backoff handling
    private TimeSpan _backoff;          // current backoff interval
    private TimeSpan _nextAttemptTime;  // absolute time when next detection attempt can start

    // Connection live tracking
    private TimeSpan _lastPacketTime;   // last packet timestamp (only valid when connected)

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the manager state machine by the supplied monotonic time.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                TryDetection(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttemptTime)
                {
                    TryDetection(now);
                }
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            default:
                break;
        }
    }

    private void TryDetection(TimeSpan now)
    {
        // Enumerate ports in ascending ordinal order
        var ports = _provider.GetPortNames()
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        foreach (var port in ports)
        {
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
                if (conn == null) continue;

                // Read all available bytes once for this tick
                var raw = conn.ReadAvailable();

                // Use a temporary assembler to detect a packet
                var temp = new PacketAssembler();
                bool packetFound = false;
                temp.PacketReceived += _ => packetFound = true;
                temp.Feed(raw);

                if (packetFound)
                {
                    // Successful detection
                    TransitionToConnected(port, conn, raw, now);
                    return;
                }

                // No packet from this port – keep the connection open for potential future reads
                // but for detection we discard it
                conn.Dispose();
            }
            catch (System.IO.IOException)
            {
                // Connection removed – discard
                conn?.Dispose();
                continue;
            }
        }

        // No port yielded a packet – schedule next detection attempt
        ScheduleNextAttempt(now);
    }

    private void TransitionToConnected(string portName, ISerialConnection conn, byte[] initialData, TimeSpan now)
    {
        // Dispose previous connection if any
        _connection?.Dispose();

        _connectedPort = portName;
        _connection = conn;

        // Create assembler for ongoing packets and forward them
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += packet =>
        {
            // All packets in the same tick share the same timestamp
            _lastPacketTime = now;
            PacketReceived?.Invoke(packet);
        };

        // Feed initial data to raise the first packet
        _assembler.Feed(initialData);

        // Reset backoff and update state
        _backoff = _options.InitialBackoff;
        _state = ConnectionState.Connected;
        // Update last packet time to now for silence tracking
        _lastPacketTime = now;
    }

    private void HandleConnected(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
        {
            // Should not happen, but safeguard
            _state = ConnectionState.WaitingToRetry;
            ScheduleNextAttempt(now);
            return;
        }

        try
        {
            var raw = _connection.ReadAvailable();
            if (raw.Length > 0)
            {
                // Feed to assembler – any packet triggers the event above
                _assembler.Feed(raw);
            }
        }
        catch (System.IO.IOException)
        {
            // Device removed
            LoseConnection(now);
            return;
        }

        // Silence detection
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            LoseConnection(now);
        }
    }

    private void LoseConnection(TimeSpan now)
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _connectedPort = null;

        // Backoff doubles after each consecutive failure
        _backoff = TimeSpan.Min(_backoff == TimeSpan.Zero ? _options.InitialBackoff : _backoff * 2,
                                _options.MaxBackoff);
        _state = ConnectionState.WaitingToRetry;
        _nextAttemptTime = now + _backoff;
    }

    private void ScheduleNextAttempt(TimeSpan now)
    {
        _backoff = TimeSpan.Min(_backoff == TimeSpan.Zero ? _options.InitialBackoff : _backoff * 2,
                                _options.MaxBackoff);
        _state = ConnectionState.WaitingToRetry;
        _nextAttemptTime = now + _backoff;
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
        _state = ConnectionState.NotStarted;
        _connectedPort = null;
    }
}
