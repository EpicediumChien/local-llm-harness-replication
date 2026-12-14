using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Imu.Core;

/// <summary>
/// Represents a serial connection that can be read from. The consumer must
/// call <see cref="ReadAvailable"/> to get all bytes that have arrived since
/// the last call. Implementations may throw <see cref="IOException"/> to
/// indicate that the device was removed.
/// </summary>
public interface ISerialConnection : IDisposable
{
    /// <summary>
    /// Reads all bytes that have arrived since the last call.
    /// </summary>
    /// <returns>Byte array containing the data read. Empty if none.</returns>
    /// <exception cref="IOException">Thrown when the device is removed.</exception>
    byte[] ReadAvailable();
}

/// <summary>
/// Provides access to available serial ports. The provider is responsible for
/// opening a port at 9600 baud and returning a connection or null if it
/// cannot be opened.
/// </summary>
public interface ISerialPortProvider
{
    /// <summary>
    /// Gets the list of port names currently available on the machine.
    /// </summary>
    IReadOnlyList<string> GetPortNames();

    /// <summary>
    /// Attempts to open the named port at 9600 baud.
    /// </summary>
    /// <param name="portName">The port name to open.</param>
    /// <returns>An <see cref="ISerialConnection"/> if successful; otherwise <c>null</c>.</returns>
    ISerialConnection? TryOpen(string portName);
}

/// <summary>
/// Current state of the <see cref="ConnectionManager"/>.
/// </summary>
public enum ConnectionState { NotStarted, Detecting, Connected, WaitingToRetry }

/// <summary>
/// Options used to configure the <see cref="ConnectionManager"/>.
/// </summary>
public sealed class ConnectionOptions
{
    public TimeSpan DetectWindow { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SilenceTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Manages detection and reconnection to an IMU over a serial port. It exposes
/// state information and raises packets when data is received.
/// </summary>
public sealed class ConnectionManager : IDisposable
{
    private readonly ISerialPortProvider _provider;
    private readonly ConnectionOptions _options;

    private ConnectionState _state = ConnectionState.NotStarted;
    private string? _connectedPort;
    private ISerialConnection? _currentConnection;
    private PacketAssembler? _assembler;

    // Timing related
    private TimeSpan? _detectionStartTime;   // when current port was opened
    private TimeSpan? _lastPacketTime;       // last packet received time (Connected state)
    private TimeSpan _waitingStartTime;      // when waiting period started
    private TimeSpan _waitDuration;          // duration of current wait
    private TimeSpan _currentBackoff;        // current backoff value

    private IReadOnlyList<string> _portNames = Array.Empty<string>();
    private int _detectionPortIndex;

    // Tick time
    private TimeSpan? _currentTick;

    private bool _disposed;

    public event Action<byte[]>? PacketReceived;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionManager"/> class.
    /// </summary>
    /// <param name="provider">Provider used to enumerate and open ports.</param>
    /// <param name="options">Optional configuration options.</param>
    public ConnectionManager(ISerialPortProvider provider, ConnectionOptions? options = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _options = options ?? new ConnectionOptions();
        _currentBackoff = _options.InitialBackoff;
    }

    /// <summary>
    /// Gets the current state of the manager.
    /// </summary>
    public ConnectionState State => _state;

    /// <summary>
    /// Gets the name of the connected port, if any.
    /// </summary>
    public string? ConnectedPort => _state == ConnectionState.Connected ? _connectedPort : null;

    /// <summary>
    /// Indicates whether the warning that data is not live should be shown.
    /// </summary>
    public bool IsWarningVisible => _state != ConnectionState.Connected;

    /// <summary>
    /// Advances the state machine based on the provided monotonic time.
    /// </summary>
    /// <param name="now">Monotonic time that must be non-decreasing.</param>
    public void Tick(TimeSpan now)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ConnectionManager));

        _currentTick = now;

        switch (_state)
        {
            case ConnectionState.NotStarted:
                _state = ConnectionState.Detecting;
                StartDetection(now);
                goto case ConnectionState.Detecting;

            case ConnectionState.Detecting:
                // If no port is currently open, try to open the next one.
                if (_currentConnection == null)
                {
                    if (!TryOpenNextPort(now))
                    {
                        // No ports left, enter waiting state.
                        TransitionToWaiting(now);
                    }
                }

                if (_currentConnection != null)
                {
                    // Read any available data and feed to assembler.
                    ReadAndFeed(now);

                    // If the detection window has expired without a packet, close and try next port.
                    if (_detectionStartTime.HasValue &&
                        now - _detectionStartTime.Value > _options.DetectWindow)
                    {
                        CloseCurrentConnection();
                        if (!TryOpenNextPort(now))
                        {
                            TransitionToWaiting(now);
                        }
                    }
                }
                break;

            case ConnectionState.Connected:
                if (_currentConnection != null)
                {
                    ReadAndFeed(now);

                    // Silence timeout check
                    if (_lastPacketTime.HasValue &&
                        now - _lastPacketTime.Value > _options.SilenceTimeout)
                    {
                        TransitionToWaiting(now);
                    }
                }
                else
                {
                    // Should not happen, recover.
                    TransitionToWaiting(now);
                }
                break;

            case ConnectionState.WaitingToRetry:
                if (now - _waitingStartTime >= _waitDuration)
                {
                    _state = ConnectionState.Detecting;
                    StartDetection(now);
                }
                break;
        }
    }

    /// <summary>
    /// Releases all resources used by the manager.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseCurrentConnection();
        PacketReceived = null;
    }

    #region Private helpers

    private void StartDetection(TimeSpan now)
    {
        _portNames = _provider.GetPortNames()
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
        _detectionPortIndex = 0;
        _currentConnection = null;
        _assembler = null;
        _detectionStartTime = null;
        _lastPacketTime = null;
        _connectedPort = null;
    }

    private bool TryOpenNextPort(TimeSpan now)
    {
        while (_detectionPortIndex < _portNames.Count)
        {
            string port = _portNames[_detectionPortIndex++];
            ISerialConnection? conn = _provider.TryOpen(port);
            if (conn != null)
            {
                _currentConnection = conn;
                _connectedPort = port;
                _assembler = new PacketAssembler();
                _assembler.PacketReceived += OnPacketReceived;
                _detectionStartTime = now;
                return true;
            }
        }
        return false;
    }

    private void ReadAndFeed(TimeSpan now)
    {
        if (_currentConnection == null) return;
        try
        {
            byte[] data = _currentConnection.ReadAvailable();
            if (data.Length > 0)
            {
                _assembler?.Feed(data);
            }
        }
        catch (IOException)
        {
            // Device removed or I/O error.
            CloseCurrentConnection();

            // In detecting mode, try next port immediately.
            if (_state == ConnectionState.Detecting)
            {
                if (!TryOpenNextPort(now))
                {
                    TransitionToWaiting(now);
                }
            }
            else if (_state == ConnectionState.Connected)
            {
                // In connected mode, any read error is a lost connection.
                TransitionToWaiting(now);
            }
        }
    }

    private void OnPacketReceived(byte[] packet)
    {
        // The time of this packet is the time of the current tick.
        TimeSpan now = _currentTick ?? TimeSpan.Zero;

        if (_state == ConnectionState.Detecting && _detectionStartTime.HasValue)
        {
            if (now - _detectionStartTime.Value <= _options.DetectWindow)
            {
                // First valid packet during detection => connect.
                TransitionToConnected(_connectedPort!, now, packet);
            }
            // else ignore packet (outside detection window)
        }
        else if (_state == ConnectionState.Connected)
        {
            _lastPacketTime = now;
            PacketReceived?.Invoke(packet);
        }
        // In other states we ignore packets.
    }

    private void TransitionToConnected(string portName, TimeSpan now, byte[] packet)
    {
        _state = ConnectionState.Connected;
        _connectedPort = portName;
        _lastPacketTime = now;
        _detectionStartTime = null;
        _waitDuration = TimeSpan.Zero; // unused
        _currentBackoff = _options.InitialBackoff; // reset backoff
        PacketReceived?.Invoke(packet);
    }

    private void TransitionToWaiting(TimeSpan now)
    {
        CloseCurrentConnection();
        _state = ConnectionState.WaitingToRetry;
        _waitingStartTime = now;
        _waitDuration = _currentBackoff;

        // Double backoff but cap at MaxBackoff
        var doubled = TimeSpan.FromTicks(_currentBackoff.Ticks * 2);
        _currentBackoff = doubled > _options.MaxBackoff ? _options.MaxBackoff : doubled;

        _connectedPort = null;
        _lastPacketTime = null;
        _detectionStartTime = null;
    }

    private void CloseCurrentConnection()
    {
        if (_currentConnection != null)
        {
            _assembler?.PacketReceived -= OnPacketReceived;
            _assembler = null;
            _currentConnection.Dispose();
            _currentConnection = null;
        }
    }

    #endregion
}
