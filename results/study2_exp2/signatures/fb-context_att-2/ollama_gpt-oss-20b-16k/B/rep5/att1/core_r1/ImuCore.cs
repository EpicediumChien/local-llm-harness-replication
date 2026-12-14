using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Connection manager that discovers an IMU on a serial port, keeps it alive,
/// and reports packet data and connection state.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;
    private Action<byte[]>? _assemblerHandler;

    private string? _currentPortName;
    private TimeSpan _detectionStart;
    private TimeSpan _lastPacketTime;
    private TimeSpan _backoff;
    private TimeSpan _nextAttemptTime;
    private TimeSpan _currentTick;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _backoff = _options.InitialBackoff;
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Advance the manager state machine using the provided monotonic time.
    /// </summary>
    public void Tick(TimeSpan now)
    {
        _currentTick = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                RunDetection(now);
                break;

            case ConnectionState.Connected:
                RunConnected(now);
                break;

            case ConnectionState.WaitingToRetry:
                if (now >= _nextAttemptTime)
                    StartDetection(now);
                break;
        }
    }

    #region Private helpers

    private void StartDetection(TimeSpan now)
    {
        DisposeConnection(); // just in case
        _state = ConnectionState.Detecting;
        _detectionStart = now;
        _connectedPort = null;
        _warningVisible = true;

        // Try to open first port that succeeds
        if (!TryOpenNextPort())
        {
            // No port could be opened
            DetectionFailed(now);
        }
    }

    private bool TryOpenNextPort()
    {
        foreach (var port in _provider.GetPortNames().OrderBy(p => p))
        {
            var conn = _provider.TryOpen(port);
            if (conn != null)
            {
                _currentConnection = conn;
                _currentPortName = port;
                SetupAssembler();
                return true;
            }
        }
        return false;
    }

    private void SetupAssembler()
    {
        _assembler = new PacketAssembler();
        _assemblerHandler = packet =>
        {
            if (_state == ConnectionState.Detecting)
            {
                if (_currentTick <= _detectionStart + _options.DetectWindow)
                {
                    _state = ConnectionState.Connected;
                    _connectedPort = _currentPortName;
                    _warningVisible = false;
                    _lastPacketTime = _currentTick;
                    _backoff = _options.InitialBackoff; // reset backoff on success
                    PacketReceived?.Invoke(packet);
                }
                // else ignore packets outside detection window
            }
            else if (_state == ConnectionState.Connected)
            {
                _lastPacketTime = _currentTick;
                PacketReceived?.Invoke(packet);
            }
        };
        _assembler.PacketReceived += _assemblerHandler;
    }

    private void RunDetection(TimeSpan now)
    {
        if (_currentConnection == null)
        {
            if (!TryOpenNextPort())
            {
                DetectionFailed(now);
                return;
            }
        }

        // Continue reading while detection window is active
        while (_state == ConnectionState.Detecting &&
               now - _detectionStart < _options.DetectWindow)
        {
            try
            {
                var data = _currentConnection.ReadAvailable();
                if (data.Length > 0)
                {
                    _assembler?.Feed(data);
                    // if packet triggers connection, the handler will change state
                    if (_state == ConnectionState.Connected)
                        break;
                }
            }
            catch (IOException)
            {
                // Reading failed – try next port immediately
                DisposeConnection();
                if (!TryOpenNextPort())
                {
                    // No more ports – detection fails
                    DetectionFailed(now);
                    return;
                }
            }
        }

        if (_state == ConnectionState.Detecting &&
            now - _detectionStart >= _options.DetectWindow)
        {
            // Detection window expired without success
            DetectionFailed(now);
        }
    }

    private void RunConnected(TimeSpan now)
    {
        try
        {
            var data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
                _assembler?.Feed(data);
        }
        catch (IOException)
        {
            ConnectionLost(now);
            return;
        }

        if (_state == ConnectionState.Connected &&
            now - _lastPacketTime > _options.SilenceTimeout)
        {
            ConnectionLost(now);
        }
    }

    private void ConnectionLost(TimeSpan now)
    {
        DisposeConnection();
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
        _warningVisible = true;
        _nextAttemptTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void DetectionFailed(TimeSpan now)
    {
        DisposeConnection();
        _state = ConnectionState.WaitingToRetry;
        _connectedPort = null;
        _warningVisible = true;
        _nextAttemptTime = now + _backoff;
        _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, _options.MaxBackoff.Ticks));
    }

    private void DisposeConnection()
    {
        if (_assembler != null && _assemblerHandler != null)
        {
            _assembler.PacketReceived -= _assemblerHandler;
            _assemblerHandler = null;
            _assembler = null;
        }
        _currentConnection?.Dispose();
        _currentConnection = null;
        _currentPortName = null;
    }

    private bool _disposed;
    public void Dispose()
    {
        if (_disposed) return;
        DisposeConnection();
        _disposed = true;
    }

    #endregion
}
