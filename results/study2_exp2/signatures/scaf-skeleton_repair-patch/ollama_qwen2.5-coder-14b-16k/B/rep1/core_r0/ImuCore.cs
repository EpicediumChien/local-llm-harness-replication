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
    private bool _isWarningVisible = true;
    private TimeSpan _nextTickTime;
    private TimeSpan _backoffTime;
    private ISerialConnection? _currentConnection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        if (now < _nextTickTime)
        {
            return;
        }

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectPort(now);
                break;
            case ConnectionState.Connected:
                MaintainConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                RetryConnection(now);
                break;
        }
    }

    public void Dispose()
    {
        _currentConnection?.Dispose();
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void DetectPort(TimeSpan now)
    {
        foreach (var portName in _provider.GetPortNames())
        {
            var connection = _provider.TryOpen(portName);
            if (connection != null)
            {
                _currentConnection = connection;
                _state = ConnectionState.Connected;
                _connectedPort = portName;
                _isWarningVisible = false;
                _lastPacketTime = now;
                _packetAssembler.PacketReceived += OnPacketReceived;
                break;
            }
        }

        if (_state != ConnectionState.Connected)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        }
    }

    private void MaintainConnection(TimeSpan now)
    {
        try
        {
            var data = _currentConnection!.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _lastPacketTime = now;
                _isWarningVisible = false;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextTickTime = now + _backoffTime;
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
            _currentConnection.Dispose();
            _currentConnection = null;
            _isWarningVisible = true;
        }
    }

    private void RetryConnection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextTickTime = now + _options.DetectWindow;
        _backoffTime = _options.InitialBackoff;
        _connectedPort = null;
        _isWarningVisible = true;
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
