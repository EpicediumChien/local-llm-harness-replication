// Reference implementation of spec/exp2/Exp2_API_Contract.md (ConnectionManager,
// FR6-FR8). Used only to validate the Experiment 2 suites (it must pass 100% of
// public and hidden tests). Never shown to the models under test.
//
// MUT_C* symbols inject one fault per decision C1-C12 for the mutation check
// (see run_mutants_exp2.ps1); the hidden suite must fail on each of them.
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
    private List<string> _ports = new();
    private int _nextPort;
    private ISerialConnection? _connection;
    private PacketAssembler? _assembler;
    private string? _port;
    private TimeSpan _now, _openedAt, _lastValidPacket, _failedAt, _wait;
    private int _failures;
    private bool _disposed;
#if MUT_C10_REUSE_ASSEMBLER
    private readonly PacketAssembler _sharedAssembler = new();
#endif

    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
#if MUT_C10_REUSE_ASSEMBLER
        _sharedAssembler.PacketReceived += OnPacket;
#endif
    }

    public ConnectionState State { get; private set; } = ConnectionState.NotStarted;
    public string? ConnectedPort => State == ConnectionState.Connected ? _port : null;
    public bool IsWarningVisible => State != ConnectionState.Connected;
    public event Action<byte[]>? PacketReceived;

    public void Tick(TimeSpan now)
    {
#if !MUT_C12_TICK_AFTER_DISPOSE_RUNS
        if (_disposed) return;
#endif
        _now = now;
        if (State == ConnectionState.NotStarted)
        {
            StartScan();
        }
        else if (State == ConnectionState.WaitingToRetry)
        {
#if MUT_C7_STRICT_WAIT
            if (now - _failedAt > _wait) StartScan();
#else
            if (now - _failedAt >= _wait) StartScan();
#endif
#if MUT_C12_ENUMERATE_DURING_WAIT
            else _provider.GetPortNames();
#endif
        }

        if (State == ConnectionState.Detecting) Detect();
        else if (State == ConnectionState.Connected) Listen();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }

    private void StartScan()
    {
        State = ConnectionState.Detecting;
        _ports = SortedPortNames();
        _nextPort = 0;
    }

    private List<string> SortedPortNames()
    {
#if MUT_C1_DESCENDING_PORTS
        return _provider.GetPortNames().OrderByDescending(p => p, StringComparer.Ordinal).ToList();
#else
        return _provider.GetPortNames().OrderBy(p => p, StringComparer.Ordinal).ToList();
#endif
    }

    private void Detect()
    {
        while (State == ConnectionState.Detecting)
        {
            if (_connection == null)
            {
#if MUT_C11_EMPTY_LIST_STAYS_DETECTING
                if (_ports.Count == 0) return;
#endif
#if MUT_C2_ENUMERATE_PER_PORT
                _ports = SortedPortNames();
#endif
                if (_nextPort >= _ports.Count)
                {
                    Fail();
                    return;
                }
                string port = _ports[_nextPort++];
                ISerialConnection? connection = _provider.TryOpen(port);
                if (connection == null)
                {
#if MUT_C4_DEFER_NEXT_PORT
                    return;
#else
                    continue;
#endif
                }
                Open(connection, port);
            }

            byte[] data;
            try
            {
                data = _connection!.ReadAvailable();
            }
            catch (IOException)
            {
                Abandon();
#if MUT_C4_DEFER_NEXT_PORT
                return;
#else
                continue;
#endif
            }
            _assembler!.Feed(data);
            if (State == ConnectionState.Connected) return;
#if MUT_C3_STRICT_EXPIRY
            if (_now - _openedAt <= _options.DetectWindow) return;
#else
            if (_now - _openedAt < _options.DetectWindow) return;
#endif
            Abandon();
        }
    }

    private void Listen()
    {
        byte[] data;
        try
        {
            data = _connection!.ReadAvailable();
        }
        catch (IOException)
        {
            Fail();
            return;
        }
        _assembler!.Feed(data);
#if MUT_C6_SILENCE_STRICT_GREATER
        if (_now - _lastValidPacket > _options.SilenceTimeout) Fail();
#else
        if (_now - _lastValidPacket >= _options.SilenceTimeout) Fail();
#endif
    }

    private void Open(ISerialConnection connection, string port)
    {
        _connection = connection;
        _port = port;
        _openedAt = _now;
#if MUT_C10_REUSE_ASSEMBLER
        _assembler = _sharedAssembler;
#else
        _assembler = new PacketAssembler();
        _assembler.PacketReceived += OnPacket;
#endif
    }

    private void OnPacket(byte[] packet)
    {
        _lastValidPacket = _now;
        if (State == ConnectionState.Detecting)
        {
            State = ConnectionState.Connected;
#if !MUT_C8_NO_RESET_FAILURE_COUNT
            _failures = 0;
#endif
#if MUT_C5_DROP_CONNECTING_PACKET
            return;
#endif
        }
        PacketReceived?.Invoke(packet);
    }

    // A port given up on during detection (open window expired or read failed).
    private void Abandon()
    {
#if !MUT_C9_LEAK_ON_ABANDON
        _connection!.Dispose();
#endif
        _connection = null;
        _assembler = null;
    }

    private void Close()
    {
        _connection?.Dispose();
        _connection = null;
        _assembler = null;
    }

    // A failed scan or a lost connection: the k-th consecutive failure waits
    // min(InitialBackoff * 2^(k-1), MaxBackoff).
    private void Fail()
    {
        Close();
        State = ConnectionState.WaitingToRetry;
        _failedAt = _now;
        _failures++;
#if MUT_C7_LINEAR_BACKOFF
        double factor = _failures;
#else
        double factor = Math.Pow(2, _failures - 1);
#endif
        double ticks = _options.InitialBackoff.Ticks * factor;
        _wait = ticks < _options.MaxBackoff.Ticks ? TimeSpan.FromTicks((long)ticks) : _options.MaxBackoff;
    }
}
