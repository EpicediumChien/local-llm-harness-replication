using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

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

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _warningVisible = true;

    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private string? _currentPortName;

    private List<string>? _sortedPorts;
    private int _portIndex;

    private TimeSpan _detectStart;
    private TimeSpan? _backoffEnd;
    private TimeSpan _backoff;
    private readonly TimeSpan _maxBackoff;

    private bool _packetReceivedThisTick;
    private bool _packetReceivedInDetecting;
    private byte[]? _lastPacket;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;
        _maxBackoff = _options.MaxBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _warningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        // Advance state machine
        if (_state == ConnectionState.NotStarted)
        {
            _state = ConnectionState.Detecting;
            _detectStart = now;
            _portIndex = 0;
        }
        else if (_state == ConnectionState.WaitingToRetry)
        {
            if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
            {
                _state = ConnectionState.Detecting;
                _detectStart = now;
                _portIndex = 0;
            }
        }

        _packetReceivedThisTick = false;
        _packetReceivedInDetecting = false;
        _lastPacket = null;

        switch (_state)
        {
            case ConnectionState.Detecting:
                Detect(now);
                break;
            case ConnectionState.Connected:
                ProcessConnected(now);
                break;
        }

        // Raise packet event if needed
        if (_state == ConnectionState.Connected && _packetReceivedThisTick)
        {
            PacketReceived?.Invoke(_lastPacket!);
        }

        // Update warning state
        if (_state == ConnectionState.Connected)
        {
            if (!_hasReceivedPacketInConnection ||
                (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout))
            {
                _warningVisible = true;
            }
            else
            {
                _warningVisible = false;
            }
        }
        else
        {
            _warningVisible = true;
        }
    }

    private void Detect(TimeSpan now)
    {
        // Prepare port list once
        if (_sortedPorts == null)
        {
            _sortedPorts = _provider.GetPortNames()
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            _portIndex = 0;
        }

        // Iterate through remaining ports until a packet is found or list exhausted
        while (_portIndex < _sortedPorts.Count)
        {
            string portName = _sortedPorts[_portIndex++];
            var conn = _provider.TryOpen(portName);
            if (conn == null) continue;

            // Opened successfully
            _connection = conn;
            _currentPortName = portName;
            _assembler = new PacketAssembler();
            _assembler.PacketReceived += OnPacketReceived;

            try
            {
                var data = _connection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler.Feed(data);
                }
            }
            catch (IOException)
            {
                DisposeConnection();
                continue; // try next port
            }

            if (_packetReceivedInDetecting)
            {
                // Successful detection
                _state = ConnectionState.Connected;
                _connectedPort = _currentPortName;
                _hasReceivedPacketInConnection = true;
                _backoff = _options.InitialBackoff;
                // No need to keep the portIndex for later
                return;
            }
            else
            {
                // No packet, close and try next
                DisposeConnection();
            }
        }

        // No port succeeded
        DisposeConnection();
        _state = ConnectionState.WaitingToRetry;
        _backoffEnd = now + _backoff;
        _backoff = TimeSpan.FromSeconds(Math.Min(_backoff.TotalSeconds * 2, _maxBackoff.TotalSeconds));
    }

    private void ProcessConnected(TimeSpan now)
    {
        if (_connection == null || _assembler == null)
        {
            // Unexpected; transition to waiting
            _state = ConnectionState.WaitingToRetry;
            _backoffEnd = now + _backoff;
            _backoff = TimeSpan.FromSeconds(Math.Min(_backoff.TotalSeconds * 2, _maxBackoff.TotalSeconds));
            _connectedPort = null;
            _hasReceivedPacketInConnection = false;
            _lastPacketTime = null;
            return;
        }

        try
        {
            var data = _connection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler.Feed(data);
            }
        }
        catch (IOException)
        {
            // Connection lost
            DisposeConnection();
            _state = ConnectionState.WaitingToRetry;
            _backoffEnd = now + _backoff;
            _backoff = TimeSpan.FromSeconds(Math.Min(_backoff.TotalSeconds * 2, _maxBackoff.TotalSeconds));
            _connectedPort = null;
            _hasReceivedPacketInConnection = false;
            _lastPacketTime = null;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacket = packet;
        _packetReceivedThisTick = true;
        if (_state == ConnectionState.Detecting)
        {
            _packetReceivedInDetecting = true;
        }
    }

    private void DisposeConnection()
    {
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnPacketReceived;
            _assembler = null;
        }
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
    }

    private bool _hasReceivedPacketInConnection;
    private TimeSpan? _lastPacketTime;

    public void Dispose()
    {
        DisposeConnection();
        _state = ConnectionState.NotStarted;
        _connectedPort = null;
        _warningVisible = true;
    }
}
