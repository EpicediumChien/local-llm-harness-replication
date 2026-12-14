using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can read available bytes from a device.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes that are currently available. Returns an empty array if nothing is available.
    /// Throws <see cref="IOException"/> if the device has been removed or any I/O error occurs.
    /// </summary>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides access to serial ports. Allows enumeration of port names and attempts to open a port.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Returns the list of available port names.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Tries to open the specified port at 9600 baud. Returns a connection or <c>null</c> if the port cannot be opened.
    /// </summary>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState
{
    /// <summary>Manager has not yet started ticking.</summary>
    NotStarted,
    /// <summary>Currently scanning ports to find an IMU.</summary>
    Detecting,
    /// <summary>Connected to an IMU and actively receiving packets.</summary>
    Connected,
    /// <summary>Waiting before the next detection attempt (back‑off).</summary>
    WaitingToRetry
}

/// <summary>
/// Options for the connection manager. All values are <see cref="TimeSpan"/>s.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages the IMU serial connection with automatic port detection, reconnection, and warning state.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private readonly PacketAssembler _assembler = new();
    private readonly Action<byte[]> _packetHandler;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPortName;
    private ISerialConnection? _connection;

    private TimeSpan _detectStart;
    private TimeSpan _lastPacketTime;
    private TimeSpan _backoffUntil;
    private int _failureCount;          // number of consecutive failures
    private IReadOnlyList<string> _sortedPorts = Array.Empty<string>();
    private int _portIndex;

    private TimeSpan _currentTick;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _packetHandler = OnPacketReceived;
    }

    /// <summary>Current state of the manager.</summary>
    public ConnectionState State => _state;

    /// <summary>Name of the currently connected port. Null if not connected.</summary>
    public string? ConnectedPort => _connectedPortName;

    /// <summary>True when the UI should display a warning (not connected).</summary>
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    /// <summary>Raised for every valid 11‑byte packet received while connected.</summary>
    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advances the manager state. <paramref name="now"/> is a monotonically increasing timestamp.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _currentTick = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                Detect(now);
                break;

            case ConnectionState.Connected:
                ConnectedTick(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _backoffUntil)
                    StartDetection(now);
                break;
        }
    }

    #region Private helpers

    private void StartDetection(TimeSpan now)
    {
        _sortedPorts = SortPorts(_provider.GetPortNames());
        _portIndex = 0;
        _state = ConnectionState.Detecting;
        MoveToNextPort(now);
    }

    private void Detect(TimeSpan now)
    {
        if (_connection == null)
        {
            // Should not happen, but handle gracefully.
            MoveToNextPort(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            // Read error while detecting: treat as non‑IMU, move to next port.
            CloseConnection();
            MoveToNextPort(now);
            return;
        }

        if (data.Length > 0)
            _assembler.Feed(data);

        if (_state == ConnectionState.Connected)
        {
            // Already connected via packet event.
            return;
        }

        // No packet yet – check if detection window expired.
        if (now - _detectStart >= _options.DetectWindow)
        {
            // No packet from this port; try next.
            CloseConnection();
            MoveToNextPort(now);
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        if (_connection == null)
        {
            // Should not happen; treat as lost connection.
            HandleFailure(now);
            return;
        }

        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            CloseConnection();
            HandleFailure(now);
            return;
        }

        if (data.Length > 0)
            _assembler.Feed(data);

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            CloseConnection();
            HandleFailure(now);
        }
    }

    private void MoveToNextPort(TimeSpan now)
    {
        while (_portIndex < _sortedPorts.Count)
        {
            string portName = _sortedPorts[_portIndex];
            _portIndex++;

            ISerialConnection? conn = _provider.TryOpen(portName);
            if (conn == null)
                continue;

            // Successfully opened a port – start detection on it.
            _connection = conn;
            _connectedPortName = portName;
            _detectStart = now;
            _assembler.PacketReceived += _packetHandler;

            // Immediately attempt detection on the opened port.
            Detect(now);
            return;
        }

        // All ports exhausted – detection failed.
        CloseConnection();
        HandleFailure(now);
    }

    private void CloseConnection()
    {
        if (_connection != null)
        {
            _assembler.PacketReceived -= _packetHandler;
            _connection.Dispose();
            _connection = null;
        }
        _connectedPortName = null;
    }

    private void HandleFailure(TimeSpan now)
    {
        _failureCount++;
        _backoffUntil = now + ComputeBackoff();
        _state = ConnectionState.WaitingToRetry;
    }

    private TimeSpan ComputeBackoff()
    {
        // backoff = InitialBackoff * 2^(failureCount-1), capped at MaxBackoff
        if (_failureCount <= 0)
            return _options.InitialBackoff;

        long factor = 1L << (_failureCount - 1);
        long ticks = _options.InitialBackoff.Ticks * factor;
        if (ticks > _options.MaxBackoff.Ticks)
            ticks = _options.MaxBackoff.Ticks;
        return TimeSpan.FromTicks(ticks);
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = _currentTick;
        if (_state == ConnectionState.Detecting)
        {
            // Successful detection → Connected
            _state = ConnectionState.Connected;
            _failureCount = 0; // reset consecutive failures
        }
        PacketReceived?.Invoke(packet);
    }

    private static IReadOnlyList<string> SortPorts(IReadOnlyList<string> ports)
    {
        var list = ports.ToList();
        list.Sort(ComparePort);
        return list;
    }

    private static int ComparePort(string a, string b)
    {
        int aNum = ExtractNumber(a);
        int bNum = ExtractNumber(b);
        if (aNum != -1 && bNum != -1)
            return aNum.CompareTo(bNum);
        return string.Compare(a, b, StringComparison.Ordinal);
    }

    private static int ExtractNumber(string s)
    {
        int i = 0;
        while (i < s.Length && !char.IsDigit(s[i]))
            i++;
        if (i == s.Length) return -1;
        int j = i;
        while (j < s.Length && char.IsDigit(s[j]))
            j++;
        string numStr = s.Substring(i, j - i);
        return int.TryParse(numStr, out int n) ? n : -1;
    }

    #endregion

    /// <summary>Disposes the connection and releases any resources.</summary>
    public void Dispose()
    {
        CloseConnection();
    }
}
