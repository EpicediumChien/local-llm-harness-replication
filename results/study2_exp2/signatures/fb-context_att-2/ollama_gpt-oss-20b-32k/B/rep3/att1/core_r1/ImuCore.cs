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
    private string? _connectedPort;
    private bool _isWarningVisible = true;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private TimeSpan? _detectStart;
    private string? _currentPortName;
    private readonly List<string> _portList = new();
    private int _currentPortIndex;
    private TimeSpan _currentBackoff;
    private TimeSpan? _backoffEnd;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _lastTickTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        _lastTickTime = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                InitializeDetection();
                // fall through
                goto case ConnectionState.Detecting;

            case ConnectionState.Detecting:
                ProcessDetection(now);
                break;

            case ConnectionState.Connected:
                ProcessConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (_backoffEnd.HasValue && now >= _backoffEnd.Value)
                {
                    // Prepare for next detection attempt
                    _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
                    InitializeDetection();
                    ProcessDetection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        CloseConnection();
        _assembler = null;
        _portList.Clear();
    }

    private void InitializeDetection()
    {
        _portList.Clear();
        _portList.AddRange(_provider.GetPortNames().OrderBy(s => s, StringComparer.Ordinal));
        _currentPortIndex = 0;
        _connection = null;
        _detectStart = null;
        _assembler = null;
        _currentPortName = null;
        _isWarningVisible = true;
    }

    private void ProcessDetection(TimeSpan now)
    {
        while (_connection == null)
        {
            if (_currentPortIndex >= _portList.Count)
            {
                // All ports exhausted
                _state = ConnectionState.WaitingToRetry;
                _backoffEnd = now + _currentBackoff;
                return;
            }

            string port = _portList[_currentPortIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn == null)
            {
                // Try next port immediately
                continue;
            }

            // Port opened
            _connection = conn;
            _detectStart = now;
            _currentPortName = port;

            var tempAssembler = new PacketAssembler();
            bool packetFound = false;
            byte[]? packet = null;
            tempAssembler.PacketReceived += p =>
            {
                packetFound = true;
                packet = p;
            };

            byte[] data;
            try
            {
                data = _connection.ReadAvailable();
            }
            catch (IOException)
            {
                CloseConnection();
                continue; // try next port
            }

            if (data.Length > 0)
            {
                tempAssembler.Feed(data);
            }

            if (packetFound)
            {
                // Successful detection
                _state = ConnectionState.Connected;
                _connectedPort = _currentPortName;
                _isWarningVisible = false;
                _lastPacketTime = now;
                _currentBackoff = _options.InitialBackoff;

                // Switch to permanent assembler for continued operation
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnPacketReceived;

                // Raise the packet to UI
                PacketReceived?.Invoke(packet);

                return;
            }

            // No packet yet; check detection window
            if (_detectStart.HasValue && now - _detectStart.Value >= _options.DetectWindow)
            {
                CloseConnection();
                continue; // try next port
            }

            // No packet and still within window; wait for next tick
            return;
        }
    }

    private void ProcessConnected(TimeSpan now)
    {
        byte[] data;
        try
        {
            data = _connection.ReadAvailable();
        }
        catch (IOException)
        {
            // Device removed
            CloseConnection();
            _state = ConnectionState.WaitingToRetry;
            _backoffEnd = now + _currentBackoff;
            _isWarningVisible = true;
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
        }

        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            // Silence timeout
            CloseConnection();
            _state = ConnectionState.WaitingToRetry;
            _backoffEnd = now + _currentBackoff;
            _isWarningVisible = true;
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        _lastPacketTime = _lastTickTime;
        PacketReceived?.Invoke(packet);
    }

    private void CloseConnection()
    {
        if (_connection != null)
        {
            _connection.Dispose();
            _connection = null;
        }
        _assembler = null;
        _detectStart = null;
        _currentPortName = null;
    }
}
