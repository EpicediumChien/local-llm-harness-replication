using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ISerialConnection? _serialConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _nextDetectionTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;
    private bool _isConnected;
    private bool _isWarningVisible;
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _backoffTime = _options.InitialBackoff;
        State = ConnectionState.NotStarted;
    }

    public ConnectionState State { get; private set; }
    public string? ConnectedPort { get; private set; }
    public bool IsWarningVisible { get => _isWarningVisible; private set => _isWarningVisible = value; }

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (State)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                if (now >= _nextDetectionTime)
                {
                    EndDetection();
                }
                else
                {
                    TryReadFromPort(now);
                }
                break;
            case ConnectionState.Connected:
                TryReadFromPort(now);
                if (now - _lastPacketTime >= _options.SilenceTimeout)
                {
                    StartWaitingToRetry(now);
                }
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    RetryConnection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        _serialConnection?.Dispose();
    }

    private void StartDetection(TimeSpan now)
    {
        State = ConnectionState.Detecting;
        _nextDetectionTime = now + _options.DetectWindow;
        foreach (var portName in _provider.GetPortNames())
        {
            if (TryConnectToPort(portName))
            {
                break;
            }
        }
    }

    private bool TryConnectToPort(string portName)
    {
        _serialConnection = _provider.TryOpen(portName);
        if (_serialConnection == null)
        {
            return false;
        }

        _isConnected = false;
        _isWarningVisible = false;
        _nextRetryTime = TimeSpan.MaxValue;
        ConnectedPort = portName;
        return true;
    }

    private void EndDetection()
    {
        if (!_isConnected)
        {
            State = ConnectionState.WaitingToRetry;
            _nextRetryTime = TimeSpan.MaxValue;
        }
        else
        {
            State = ConnectionState.Connected;
            _lastPacketTime = _nextDetectionTime;
        }
    }

    private void StartWaitingToRetry(TimeSpan now)
    {
        State = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _serialConnection?.Dispose();
        _serialConnection = null;
        _isWarningVisible = true;
    }

    private void RetryConnection(TimeSpan now)
    {
        State = ConnectionState.Detecting;
        _nextRetryTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _serialConnection?.Dispose();
        _serialConnection = null;
    }

    private void TryReadFromPort(TimeSpan now)
    {
        if (_serialConnection == null)
        {
            return;
        }

        try
        {
            byte[] data = _serialConnection.ReadAvailable();
            _packetAssembler.Feed(data);
            _lastPacketTime = now;
            _isWarningVisible = false;
        }
        catch (IOException)
        {
            StartWaitingToRetry(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        _isConnected = true;
        _isWarningVisible = false;
        _backoffTime = _options.InitialBackoff;
        PacketReceived?.Invoke(packet);
    }
}
