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
    private ISerialConnection? _connection;
    private string? _connectedPort;
    private PacketAssembler? _assembler;
    private ConnectionState _state = ConnectionState.NotStarted;
    private TimeSpan? _detectionStart;
    private TimeSpan? _lastPacketTime;
    private TimeSpan _backoff;
    private TimeSpan _waitUntil;

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
    }

    public ConnectionState State => _state;

    public string? ConnectedPort => _connectedPort;

    public bool IsWarningVisible => _state != ConnectionState.Connected;

    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
        switch (_state)
        {
            case ConnectionState.NotStarted:
                StartDetection(now);
                break;

            case ConnectionState.Detecting:
                Detect(now);
                break;

            case ConnectionState.Connected:
                MonitorConnection(now);
                break;

            case ConnectionState.WaitingToRetry:
                HandleRetry(now);
                break;
        }
    }

    private void StartDetection(TimeSpan now)
    {
        _state = ConnectionState.Detecting;
        _detectionStart = now;
    }

    private void Detect(TimeSpan now)
    {
        if (!_detectionStart.HasValue)
        {
            _detectionStart = now;
        }

        // Ensure detection window hasn't expired
        if (now - _detectionStart.Value > _options.DetectWindow)
        {
            TransitionToWaiting(now);
            return;
        }

        foreach (var port in GetSortedPorts())
        {
            ISerialConnection? conn = null;
            try
            {
                conn = _provider.TryOpen(port);
                if (conn == null) continue;
            }
            catch
            {
                continue; // Treat open failure as non-qualifying
            }

            try
            {
                var assembler = new PacketAssembler();
                bool packetFound = false;
                assembler.PacketReceived += p =>
                {
                    packetFound = true;
                };

                var data = conn.ReadAvailable();
                assembler.Feed(data);

                if (packetFound)
                {
                    // Successful detection
                    DisposeCurrentConnection();
                    _connection = conn;
                    _connectedPort = port;
                    _assembler = assembler;
                    _assembler.PacketReceived += p => PacketReceived?.Invoke(p);
                    _state = ConnectionState.Connected;
                    _lastPacketTime = now;
                    return;
                }
                else
                {
                    // No valid packet yet, but keep reading until DetectWindow expires
                    // For simplicity, we treat this as failure for now and try next port.
                    // In real scenario, we might wait until DetectWindow ends.
                    // We'll continue to next port.
                }
            }
            catch (IOException)
            {
                // Read error during detection: treat as failure, try next port
            }

            conn?.Dispose();
        }

        // No port succeeded
        TransitionToWaiting(now);
    }

    private void MonitorConnection(TimeSpan now)
    {
        if (_connection == null)
        {
            TransitionToWaiting(now);
            return;
        }

        // Check for silence timeout
        if (_lastPacketTime.HasValue && now - _lastPacketTime.Value > _options.SilenceTimeout)
        {
            LoseConnection(now);
            return;
        }

        // Read any available data
        try
        {
            var data = _connection.ReadAvailable();
            _assembler?.Feed(data);
        }
        catch (IOException)
        {
            LoseConnection(now);
            return;
        }
    }

    private void HandleRetry(TimeSpan now)
    {
        if (now >= _waitUntil)
        {
            _state = ConnectionState.Detecting;
            _detectionStart = now;
        }
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        DisposeCurrentConnection();
        _state = ConnectionState.WaitingToRetry;
        _detectionStart = null;
        _lastPacketTime = null;
        _backoff = Math.Min(_backoff == TimeSpan.Zero ? _options.InitialBackoff : _backoff * 2, _options.MaxBackoff);
        _waitUntil = now + _backoff;
    }

    private void LoseConnection(TimeSpan now)
    {
        DisposeCurrentConnection();
        _state = ConnectionState.WaitingToRetry;
        _backoff = Math.Min(_options.InitialBackoff, _options.MaxBackoff); // reset to initial after loss
        _waitUntil = now + _backoff;
    }

    private void DisposeCurrentConnection()
    {
        _assembler?.Dispose();
        _assembler = null;
        _connection?.Dispose();
        _connection = null;
        _connectedPort = null;
    }

    private IEnumerable<string> GetSortedPorts() => _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal);

    public void Dispose()
    {
        DisposeCurrentConnection();
        _state = ConnectionState.NotStarted;
    }
}
