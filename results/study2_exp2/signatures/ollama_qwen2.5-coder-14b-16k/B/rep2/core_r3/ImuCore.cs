using System;
using System.Collections.Generic;
using System.IO;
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
        private TimeSpan _nextTick;
        private TimeSpan _backoff;
        private TimeSpan _lastDataReceived;
        private string? _connectedPort;
        private bool _isWarningVisible;
        private ConnectionState _state;

        public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
        {
            _provider = provider;
            _options = options ?? new ConnectionOptions();
            _packetAssembler = new PacketAssembler();
            _packetAssembler.PacketReceived += OnPacketReceived;
            _state = ConnectionState.NotStarted;
            _isWarningVisible = true;
            _backoff = _options.InitialBackoff;
        }

        public ConnectionState State => _state;
        public string? ConnectedPort => _connectedPort;
        public bool IsWarningVisible => _isWarningVisible;
        public event Action<byte[]>? PacketReceived;

        public void Tick(TimeSpan now)
        {
            if (now < _nextTick) return;

            switch (_state)
            {
                case ConnectionState.NotStarted:
                    StartDetection(now);
                    break;
                case ConnectionState.Detecting:
                    if (now >= _nextTick)
                    {
                        StopDetection();
                        if (_connectedPort == null)
                        {
                            EnterWaitingToRetry(now);
                        }
                    }
                    break;
                case ConnectionState.Connected:
                    try
                    {
                        byte[] data = _connection!.ReadAvailable();
                        _packetAssembler.Feed(data);
                        if (data.Length > 0)
                        {
                            _lastDataReceived = now;
                        }
                        if (now - _lastDataReceived >= _options.SilenceTimeout)
                        {
                            EnterWaitingToRetry(now);
                        }
                    }
                    catch (IOException)
                    {
                        EnterWaitingToRetry(now);
                    }
                    break;
                case ConnectionState.WaitingToRetry:
                    if (now >= _nextTick)
                    {
                        StartDetection(now);
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _connection?.Dispose();
        }

        private void StartDetection(TimeSpan now)
        {
            _state = ConnectionState.Detecting;
            _connectedPort = null;
            _isWarningVisible = true;
            _nextTick = now + _options.DetectWindow;
            foreach (string port in _provider.GetPortNames())
            {
                _connection = _provider.TryOpen(port);
                if (_connection != null)
                {
                    _connectedPort = port;
                    _isWarningVisible = false;
                    _state = ConnectionState.Connected;
                    _lastDataReceived = now;
                    break;
                }
            }
        }

        private void StopDetection()
        {
            _connection?.Dispose();
            _connection = null;
        }

        private void EnterWaitingToRetry(TimeSpan now)
        {
            _state = ConnectionState.WaitingToRetry;
            _isWarningVisible = true;
            _backoff = Math.Min(_backoff * 2, _options.MaxBackoff);
            _nextTick = now + _backoff;
        }

        private void OnPacketReceived(byte[] packet)
        {
            PacketReceived?.Invoke(packet);
        }
    }
}
