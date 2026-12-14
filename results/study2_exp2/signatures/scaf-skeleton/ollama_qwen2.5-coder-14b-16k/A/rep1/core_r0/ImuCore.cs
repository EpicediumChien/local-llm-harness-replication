using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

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
    private ConnectionState _state;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private ISerialConnection? _serialConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _nextDetectionTime;
    private TimeSpan _nextRetryTime;
    private TimeSpan _backoffTime;
    private TimeSpan _lastPacketTime;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _backoffTime = _options.InitialBackoff;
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
                if (now >= _nextDetectionTime)
                {
                    StopDetection();
                    if (_connectedPort == null)
                    {
                        StartWaitingToRetry(now);
                    }
                    else
                    {
                        StartConnected(now);
                    }
                }
                break;
            case ConnectionState.Connected:
                if (now >= _nextRetryTime)
                {
                    StartWaitingToRetry(now);
                }
                else if (now >= _lastPacketTime + _options.SilenceTimeout)
                {
                    StartWaitingToRetry(now);
                }
                else
                {
                    ReadFromPort(now);
                }
                break;
            case ConnectionState.WaitingToRetry:
                if (now >= _nextRetryTime)
                {
                    StartDetection(now);
                }
                break;
        }
    }

    public void Dispose()
    {
        StopDetection();
        _serialConnection?.Dispose();
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _nextDetectionTime = now + _options.DetectWindow;
        _connectedPort = null;
        _isWarningVisible = false;
        _backoffTime = _options.InitialBackoff;
        foreach (var portName in _provider.GetPortNames())
        {
            _serialConnection = _provider.TryOpen(portName);
            if (_serialConnection != null)
            {
                _connectedPort = portName;
                break;
            }
        }
    }

    private void StopDetection()
    {
        _serialConnection?.Dispose();
        _serialConnection = null;
    }

    private void StartConnected(TimeSpan now)
    {
        _state = ConnectionState.Connected;
        _lastPacketTime = now;
        _isWarningVisible = false;
    }

    private void StartWaitingToRetry(TimeSpan now)
    {
        _state = ConnectionState.WaitingToRetry;
        _nextRetryTime = now + _backoffTime;
        _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        _isWarningVisible = true;
        _serialConnection?.Dispose();
        _serialConnection = null;
    }

    private void ReadFromPort(TimeSpan now)
    {
        try
        {
            var data = _serialConnection!.ReadAvailable();
            if (data.Length > 0)
            {
                _packetAssembler.Feed(data);
                _lastPacketTime = now;
                _isWarningVisible = false;
            }
        }
        catch (IOException)
        {
            StartWaitingToRetry(now);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
