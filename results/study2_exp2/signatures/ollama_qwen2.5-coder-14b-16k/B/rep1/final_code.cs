using System;
using System.Collections.Generic;
using System.Linq;

namespace Imu.Core
{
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
        private PacketAssembler _packetAssembler;
        private TimeSpan _lastPacketTime;
        private TimeSpan _nextRetryTime;
        private TimeSpan _backoff;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _lastPacketTime = TimeSpan.Zero;
            _nextRetryTime = TimeSpan.Zero;
            _backoff = _options.InitialBackoff;
        }

        public ConnectionState State { get; private set; } = ConnectionState.NotStarted;
        public string? ConnectedPort { get; private set; }
        public bool IsWarningVisible => State != ConnectionState.Connected;

        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            switch (State)
            {
                case ConnectionState.NotStarted:
                    State = ConnectionState.Detecting;
                    _nextRetryTime = now + TimeSpan.Zero;
                    break;

                case ConnectionState.Detecting:
                    if (now >= _nextRetryTime)
                    {
                        if (TryConnect(now))
                        {
                            State = ConnectionState.Connected;
                            _lastPacketTime = now;
                        }
                        else
                        {
                            State = ConnectionState.WaitingToRetry;
                            _nextRetryTime = now + _backoff;
                            _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                        }
                    }
                    break;

                case ConnectionState.Connected:
                    if (now >= _nextRetryTime)
                    {
                        State = ConnectionState.Detecting;
                        _nextRetryTime = now + TimeSpan.Zero;
                        _backoff = _options.InitialBackoff;
                    }
                    else
                    {
                        try
                        {
                            byte[] data = _connection.ReadAvailable();
                            _packetAssembler.Feed(data);
                            if (data.Length > 0)
                            {
                                _lastPacketTime = now;
                            }
                        }
                        catch (IOException)
                        {
                            State = ConnectionState.WaitingToRetry;
                            _nextRetryTime = now + _backoff;
                            _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
                        }
                    }
                    break;

                case ConnectionState.WaitingToRetry:
                    if (now >= _nextRetryTime)
                    {
                        State = ConnectionState.Detecting;
                        _nextRetryTime = now + TimeSpan.Zero;
                        _backoff = _options.InitialBackoff;
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
        }

        private bool TryConnect(TimeSpan now)
        {
            foreach (string port in _provider.GetPortNames())
            {
                _connection?.Dispose();
                _connection = _provider.TryOpen(port);
                if (_connection == null) continue;

                try
                {
                    byte[] data = _connection.ReadAvailable();
                    _packetAssembler.Feed(data);
                    if (_packetAssembler.PacketReceived != null)
                    {
                        _lastPacketTime = now;
                        ConnectedPort = port;
                        return true;
                    }
                }
                catch (IOException)
                {
                    _connection?.Dispose();
                    _connection = null;
                }
            }

            return false;
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
