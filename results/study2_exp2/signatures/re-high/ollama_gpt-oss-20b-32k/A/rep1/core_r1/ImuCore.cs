using System;
using System.IO;
using System.Collections.Generic;

namespace Imu.Core;

public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;
    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _serial;
    private PacketAssembler? _assembler;
    private string? _detectingPortName;
    private IReadOnlyList<string> _portNamesToTry = Array.Empty<string>();
    private int _currentDetectIndex;
    private TimeSpan _detectStart;
    private TimeSpan _lastPacketTime;
    private TimeSpan _currentBackoff;
    private TimeSpan? _retryScheduledAt;
    private TimeSpan? _tickNow;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;
    public bool IsWarningVisible => _state != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        _tickNow = now;
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;
            case ConnectionState.Detecting:
                DetectingTick(now);
                break;
            case ConnectionState.Connected:
                ConnectedTick(now);
                break;
            case ConnectionState.WaitingToRetry:
                WaitingTick(now);
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _connectedPort = null;
        _portNamesToTry = _provider.GetPortNames();
        _currentDetectIndex = 0;
        TryNextPort(now);
    }

    private void DetectingTick(TimeSpan now)
    {
        if (_serial == null)
        {
            TryNextPort(now);
            return;
        }

        byte[] data;
        try
        {
            data = _serial.ReadAvailable();
        }
        catch (IOException)
        {
            _connectedPort = null;
            CloseSerial();
            ScheduleRetry(now);
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
        }

        if (_state == ConnectionState.Detecting && now - _detectStart > _options.DetectWindow)
        {
            TryNextPort(now);
        }
    }

    private void ConnectedTick(TimeSpan now)
    {
        if (_serial == null)
        {
            _connectedPort = null;
            ScheduleRetry(now);
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        byte[] data;
        try
        {
            data = _serial.ReadAvailable();
        }
        catch (IOException)
        {
            _connectedPort = null;
            CloseSerial();
            ScheduleRetry(now);
            _state = ConnectionState.WaitingToRetry;
            return;
        }

        if (data.Length > 0)
        {
            _assembler?.Feed(data);
        }

        if (now - _lastPacketTime > _options.SilenceTimeout)
        {
            _connectedPort = null;
            CloseSerial();
            ScheduleRetry(now);
            _state = ConnectionState.WaitingToRetry;
        }
    }

    private void WaitingTick(TimeSpan now)
    {
        if (_retryScheduledAt.HasValue && now >= _retryScheduledAt.Value)
        {
            StartDetection(now);
        }
    }

    private void TryNextPort(TimeSpan now)
    {
        CloseSerial();

        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnAssemblerPacketReceived;
        }

        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnAssemblerPacketReceived;

        while (_currentDetectIndex < _portNamesToTry.Count)
        {
            string portName = _portNamesToTry[_currentDetectIndex];
            _currentDetectIndex++;

            var conn = _provider.TryOpen(portName);
            if (conn != null)
            {
                _serial = conn;
                _detectingPortName = portName;
                _detectStart = now;
                return;
            }
        }

        ScheduleRetry(now);
        _state = ConnectionState.WaitingToRetry;
    }

    private void ScheduleRetry(TimeSpan now)
    {
        _retryScheduledAt = now + _currentBackoff;
        _currentBackoff = TimeSpan.FromTicks(Math.Min(_currentBackoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void CloseSerial()
    {
        _serial?.Dispose();
        _serial = null;
    }

    private void OnAssemblerPacketReceived(byte[] packet)
    {
        if (!_tickNow.HasValue) return;
        var packetTime = _tickNow.Value;

        _lastPacketTime = packetTime;

        if (_state == ConnectionState.Detecting)
        {
            _connectedPort = _detectingPortName;
            _state = ConnectionState.Connected;
            _currentBackoff = _options.InitialBackoff;
            PacketReceived?.Invoke(packet);
        }
        else if (_state == ConnectionState.Connected)
        {
            PacketReceived?.Invoke(packet);
        }
    }

    public void Dispose()
    {
        CloseSerial();
        if (_assembler != null)
        {
            _assembler.PacketReceived -= OnAssemblerPacketReceived;
        }
    }
}
