using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

public interface ISerialConnection : IDisposable
{
    byte[] ReadAvailable();
}

public interface ISerialPortProvider
{
    IReadOnlyList<string> GetPortNames();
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
    public ConnectionState State => _state;

    private string? _connectedPort;
    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private Action<byte[]>? _assemblerHandler;

    private IReadOnlyList<string>? _portList;
    private int _currentPortIndex;
    private TimeSpan? _detectionStart;
    private TimeSpan? _portOpenStart;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _currentBackoff;
    private TimeSpan _waitingUntil;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                _currentBackoff = _options.InitialBackoff;
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                HandleDetection(now);
                break;

            case ConnectionState.Connected:
                HandleConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _waitingUntil)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        DisposeDetectionResources();

        _portList = _provider.GetPortNames()
                              .OrderBy(name => name, StringComparer.Ordinal)
                              .ToArray();
        _currentPortIndex = 0;
        _detectionStart = now;
        _state = ConnectionState.Detecting;

        // Attempt to open the first port immediately
        if (_portList.Count > 0)
        {
            TryOpenNextPort(now);
        }
        else
        {
            ScheduleDetectionFailure(now);
        }
    }

    private void HandleDetection(TimeSpan now)
    {
        // If detection window expired for current port without a packet
        if (_connection != null && _portOpenStart.HasValue &&
            now >= _portOpenStart.Value + _options.DetectWindow)
        {
            DisposeCurrentResources();
            TryOpenNextPort(now);
            return;
        }

        // If we have no active connection yet, try to open next port
        if (_connection == null)
        {
            if (_currentPortIndex < _portList!.Count)
            {
                TryOpenNextPort(now);
            }
            else
            {
                ScheduleDetectionFailure(now);
            }
            return;
        }

        // Read data from the currently open port
        ReadAndFeed(_connection, _assembler!);
    }

    private void HandleConnected(TimeSpan now)
    {
        ReadAndFeed(_connection!, _assembler!);

        if (_lastPacketTime.HasValue &&
            now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            // Silence timeout reached
            ScheduleDetectionFailure(now);
        }
    }

    private void ReadAndFeed(ISerialConnection connection, PacketAssembler assembler)
    {
        try
        {
            var data = connection.ReadAvailable();
            if (data.Length > 0)
            {
                assembler.Feed(data);
            }
        }
        catch (IOException)
        {
            // Read error – treat as lost connection
            ScheduleDetectionFailure(_currentTickTime);
        }
    }

    private void TryOpenNextPort(TimeSpan now)
    {
        while (_currentPortIndex < _portList!.Count)
        {
            string port = _portList[_currentPortIndex++];
            var conn = _provider.TryOpen(port);
            if (conn == null)
            {
                continue; // try next port
            }

            // Open succeeded – set up assembler
            _connection = conn;
            _assembler = new PacketAssembler();
            _assemblerHandler = OnAssemblerPacketReceived;
            _assembler.PacketReceived += _assemblerHandler;

            // Record when the port was opened
            _portOpenStart = now;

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
                DisposeCurrentResources();
                continue; // try next port
            }

            // If a packet was received during this feed, handler will have transitioned state
            return;
        }

        // No port succeeded
        ScheduleDetectionFailure(now);
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        if (_state == ConnectionState.Detecting)
        {
            // Determine the port that was opened for this packet
            string portName = _portList![_currentPortIndex - 1];
            TransitionToConnected(packet, portName, _currentTickTime);
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = _currentTickTime;
            PacketReceived?.Invoke(packet);
        }
    }

    private void TransitionToConnected(byte[] packet, string portName, TimeSpan now)
    {
        _connectedPort = portName;
        _state = ConnectionState.Connected;
        _lastPacketTime = now;
        _currentBackoff = _options.InitialBackoff;
        PacketReceived?.Invoke(packet);
    }

    private void ScheduleDetectionFailure(TimeSpan now)
    {
        DisposeDetectionResources();
        _state = ConnectionState.WaitingToRetry;
        _waitingUntil = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void DisposeDetectionResources()
    {
        DisposeCurrentResources();
        _detectionStart = null;
        _portOpenStart = null;
    }

    private void DisposeCurrentResources()
    {
        if (_assembler != null && _assemblerHandler != null)
        {
            _assembler.PacketReceived -= _assemblerHandler;
        }
        _assembler = null;
        _assemblerHandler = null;

        if (_connection != null)
        {
            _connection.Dispose();
        }
        _connection = null;
    }

    public void Dispose()
    {
        DisposeDetectionResources();
        _state = ConnectionState.NotStarted;
    }

    // Store current tick for use in read error handling
    private TimeSpan _currentTickTime;
    private void SetCurrentTick(TimeSpan now) => _currentTickTime = now;
}
