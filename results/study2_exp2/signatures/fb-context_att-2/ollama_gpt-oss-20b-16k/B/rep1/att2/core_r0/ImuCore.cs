using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Manages a serial IMU connection with automatic port detection,
/// reconnection, and warning handling.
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
    private int _failureCount;          // 0 = no failure yet
    private IReadOnlyList<string> _sortedPorts = Array.Empty<string>();
    private int _portIndex;

    private TimeSpan _currentTick;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _packetHandler = OnPacketReceived;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPortName;
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advance the manager state using a monotonic time stamp.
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
            // Should not happen; try next port.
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
            // Packet already handled by handler.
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
            _lastPacketTime = _currentTick;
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

    public void Dispose()
    {
        CloseConnection();
    }
}
