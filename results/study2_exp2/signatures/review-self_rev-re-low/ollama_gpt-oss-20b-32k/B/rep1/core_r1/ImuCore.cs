using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

#region Interfaces & Types

public interface ISerialConnection : IDisposable
{
    // Bytes received since the previous call (empty array if none).
    // Throws System.IO.IOException if the device has been removed.
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
    // Opens the port at 9600 baud; returns null if it cannot be opened (e.g. busy).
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

#endregion

#region Existing Packet Handling

public static class PacketValidator
{
    public static bool IsValidChecksum(byte[] packet)
    {
        int sum = 0;
        for (int i = 0; i < 10; i++) sum += packet[i];
        return (sum & 0xFF) == packet[10];
    }
}

public sealed class PacketAssembler
{
    private const int PacketLength = 11;
    private readonly byte[] _buffer = new byte[PacketLength];
    private int _count;

    public event Action<byte[]>? PacketReceived;

    public void Feed(byte[] data)
    {
        foreach (byte b in data)
        {
            if (_count == 0 && b != 0x55) continue;
            _buffer[_count++] = b;
            if (_count < PacketLength) continue;
            _count = 0;
            if (!PacketValidator.IsValidChecksum(_buffer)) continue;
            PacketReceived?.Invoke((byte[])_buffer.Clone());
        }
    }
}

#endregion

#region Connection Manager

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    // Current state
    private ConnectionState _state;
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    // Connection & assembler
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;

    // Detection flags
    private bool _packetReceivedInDetection;
    private bool _waitForWindow;
    private TimeSpan _windowStart;

    // Connected packet flag
    private bool _packetReceivedInConnected;

    // Port enumeration
    private string[]? _portsList;
    private int _attemptIndex;

    // Backoff
    private TimeSpan _backoffStart;
    private TimeSpan _backoffDuration;   // current backoff to use
    private TimeSpan _nextBackoff;       // next backoff after failure

    // Last packet timestamp (monotonic time)
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();

        _state = ConnectionState.NotStarted;
        _backoffDuration = _options.InitialBackoff;
        _nextBackoff = _options.InitialBackoff;
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                goto case ConnectionState.Detecting;
            case ConnectionState.Detecting:
                ProcessDetecting(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
            case ConnectionState.WaitingToRetry:
                ProcessWaitingToRetry(now);
                break;
        }
    }

    private void ProcessDetecting(TimeSpan now)
    {
        // Initialize ports list once
        if (_portsList == null)
        {
            _portsList = _provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            _attemptIndex = 0;
        }

        // If waiting for detection window to elapse
        if (_waitForWindow)
        {
            if (now - _windowStart >= _options.DetectWindow)
            {
                // Successful detection; connect immediately
                FinishDetection(_connection!, _portsList[_attemptIndex], now);
                _waitForWindow = false;
            }
            return;
        }

        // Open next port if not yet opened
        if (_connection == null)
        {
            if (_attemptIndex >= _portsList.Length)
            {
                // No more ports: detection failed
                FailDetection(now);
                return;
            }

            string port = _portsList[_attemptIndex];
            _connection = _provider.TryOpen(port);
            if (_connection == null)
            {
                _attemptIndex++;
                ProcessDetecting(now); // try next port immediately
                return;
            }

            // Set up detection assembler
            _packetReceivedInDetection = false;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnDetectionPacketReceived;
        }

        // Read data from the current port
        try
        {
            byte[] data = _connection.ReadAvailable();
            if (data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            // Read error: discard port and try next
            DisposeCurrent();
            _attemptIndex++;
            ProcessDetecting(now);
            return;
        }

        // Check if a valid packet was received
        if (_packetReceivedInDetection)
        {
            if (_attemptIndex == _portsList.Length - 1)
            {
                // Last port and packet received: connect immediately
                FinishDetection(_connection!, _portsList[_attemptIndex], now);
                _packetReceivedInDetection = false;
            }
            else
            {
                // Start waiting for detection window
                _waitForWindow = true;
                _windowStart = now;
            }
            return;
        }

        // No packet yet; keep waiting for next tick
    }

    private void ProcessConnected(TimeSpan now)
    {
        _packetReceivedInConnected = false;

        try
        {
            byte[] data = _connection?.ReadAvailable() ?? Array.Empty<byte>();
            if (data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            LoseConnection(now);
            return;
        }

        if (_packetReceivedInConnected)
        {
            _lastPacketTime = now;
        }

        // Silence timeout check
        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            LoseConnection(now);
        }
    }

    private void ProcessWaitingToRetry(TimeSpan now)
    {
        if (now - _backoffStart >= _backoffDuration)
        {
            // Backoff elapsed; start detection immediately in the same tick
            _state = ConnectionState.Detecting;
            _portsList = null;
            _attemptIndex = 0;
            ProcessDetecting(now);
        }
    }

    private void FailDetection(TimeSpan now)
    {
        DisposeCurrent();

        // Reset connected port
        _connectedPort = null;

        // Prepare backoff
        _backoffStart = now;
        _backoffDuration = _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _state = ConnectionState.WaitingToRetry;
    }

    private void LoseConnection(TimeSpan now)
    {
        DisposeCurrent();

        // Reset connected port
        _connectedPort = null;

        // Prepare backoff
        _backoffStart = now;
        _backoffDuration = _nextBackoff;
        _nextBackoff = TimeSpan.FromTicks(Math.Min(_nextBackoff.Ticks * 2, _options.MaxBackoff.Ticks));

        _state = ConnectionState.WaitingToRetry;
    }

    private void FinishDetection(ISerialConnection conn, string port, TimeSpan now)
    {
        ResetDetectionResources();

        _connection = conn;
        _connectedPort = port;
        _lastPacketTime = now;
        _state = ConnectionState.Connected;

        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnConnectedPacketReceived;
    }

    private void ResetDetectionResources()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnDetectionPacketReceived;
            _assembler.PacketReceived -= OnConnectedPacketReceived;
            _assembler = null;
        }
    }

    private void OnDetectionPacketReceived(byte[] packet)
    {
        _packetReceivedInDetection = true;
    }

    private void OnConnectedPacketReceived(byte[] packet)
    {
        _packetReceivedInConnected = true;
        PacketReceived?.Invoke(packet);
    }

    private void DisposeCurrent()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnDetectionPacketReceived;
            _assembler.PacketReceived -= OnConnectedPacketReceived;
            _assembler = null;
        }
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
    }

    public void Dispose()
    {
        DisposeCurrent();
    }
}

#endregion
