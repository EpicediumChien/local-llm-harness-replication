using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private bool _isWarningVisible = true;
    private ISerialConnection? _currentConnection;
    private PacketAssembler _packetAssembler = new PacketAssembler();
    private TimeSpan _lastPacketTime;
    private TimeSpan _nextRetryTime;
    private int _retryAttempts;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler.PacketReceived += OnPacketReceived;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _connectedPort;
    public bool IsWarningVisible => _isWarningVisible;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectIMU(now);
                break;
            case ConnectionState.Connected:
                CheckConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitForRetry(now);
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
        _nextRetryTime = now + _options.DetectWindow;
        _retryAttempts = 0;
    }

    private void DetectIMU(TimeSpan now)
    {
        foreach (var port in _provider.GetPortNames())
        {
            _currentConnection?.Dispose();
            _currentConnection = _provider.TryOpen(port);
            if (_currentConnection == null) continue;

            _connectedPort = port;
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            _isWarningVisible = false;
            return;
        }

        if (now >= _nextRetryTime)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _options.InitialBackoff;
            _retryAttempts = 1;
        }
    }

    private void CheckConnection(TimeSpan now)
    {
        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _options.InitialBackoff;
            _retryAttempts = 1;
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
            return;
        }

        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (data.Length > 0) _lastPacketTime = now;
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
            _nextRetryTime = now + _options.InitialBackoff;
            _retryAttempts = 1;
            _isWarningVisible = true;
            _currentConnection?.Dispose();
            _currentConnection = null;
        }
    }

    private void WaitForRetry(TimeSpan now)
    {
        if (now >= _nextRetryTime)
        {
            StartDetection(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
