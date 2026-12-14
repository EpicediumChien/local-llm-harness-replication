using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state;
    private string? _connectedPort;
    private bool _isWarningVisible;
    private ISerialConnection? _currentConnection;
    private PacketAssembler _packetAssembler;
    private TimeSpan _lastPacketTime;
    private TimeSpan _backoffTime;
    private List<string> _detectedPorts;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider;
        _options = options ?? new ConnectionOptions();
        _state = ConnectionState.NotStarted;
        _packetAssembler = new PacketAssembler();
        _packetAssembler.PacketReceived += OnPacketReceived;
        _detectedPorts = new List<string>();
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
                ContinueDetection(now);
                break;
            case ConnectionState.Connected:
                CheckConnection(now);
                break;
            case ConnectionState.WaitingToRetry:
                CheckRetry(now);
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
        _detectedPorts = _provider.GetPortNames().ToList();
        _detectedPorts.Sort(StringComparer.Ordinal);
        _backoffTime = _options.InitialBackoff;
        _lastPacketTime = now;
    }

    private void ContinueDetection(TimeSpan now)
    {
        if (_detectedPorts.Count == 0)
        {
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        string port = _detectedPorts[0];
        _detectedPorts.RemoveAt(0);
        _currentConnection = _provider.TryOpen(port);
        if (_currentConnection != null)
        {
            _connectedPort = port;
            _state = ConnectionState.Connected;
            _lastPacketTime = now;
            _isWarningVisible = false;
        }
    }

    private void CheckConnection(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            _packetAssembler.Feed(data);
            if (data.Length > 0)
            {
                _lastPacketTime = now;
            }
        }
        catch (IOException)
        {
            _state = ConnectionState.WaitingToRetry;
        }

        if (now - _lastPacketTime >= _options.SilenceTimeout)
        {
            _state = ConnectionState.WaitingToRetry;
        }

        _isWarningVisible = _state != ConnectionState.Connected;
    }

    private void CheckRetry(TimeSpan now)
    {
        if (now - _lastPacketTime >= _backoffTime)
        {
            StartDetection(now);
            _backoffTime = Math.Min(_backoffTime * 2, _options.MaxBackoff);
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        PacketReceived?.Invoke(packet);
    }
}
