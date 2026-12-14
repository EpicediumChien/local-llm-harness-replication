// Reference implementation of spec/API_Contract.md. Used only to validate the
// test suites (it must pass 100% of public and hidden tests). Never shown to
// the models under test.
//
// MUT_* symbols inject single, realistic faults for the mutation check
// (see run_mutants.ps1); a useful suite must fail on each of them.
using System;
using System.Collections.Generic;

namespace Imu.Core;

public enum PacketType { Acceleration, Gyroscope, Angle, Unknown }

public readonly record struct Vector3D(double X, double Y, double Z);

public static class PacketValidator
{
    public static bool IsValidChecksum(byte[] packet)
    {
        int sum = 0;
#if MUT_CHECKSUM_INCLUDES_LAST
        for (int i = 0; i < 11; i++) sum += packet[i];
#else
        for (int i = 0; i < 10; i++) sum += packet[i];
#endif
#if MUT_CHECKSUM_REQUIRES_HEADER
        if (packet[0] != 0x55) return false;
#endif
        return (sum & 0xFF) == packet[10];
    }
}

public static class PacketClassifier
{
    public static PacketType Classify(byte typeCode) => typeCode switch
    {
        0x51 => PacketType.Acceleration,
        0x52 => PacketType.Gyroscope,
        0x53 => PacketType.Angle,
#if MUT_CLASSIFY_OFF_BY_ONE
        0x54 => PacketType.Angle,
#endif
        _ => PacketType.Unknown,
    };
}

public static class SensorConverter
{
    public static Vector3D Convert(byte[] payload, PacketType type)
    {
        double scale = type switch
        {
            PacketType.Acceleration => 16.0,
            PacketType.Gyroscope => 2000.0,
#if MUT_ANGLE_SCALE_360
            PacketType.Angle => 360.0,
#else
            PacketType.Angle => 180.0,
#endif
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };
        return new Vector3D(Axis(payload[0], payload[1], scale),
                            Axis(payload[2], payload[3], scale),
                            Axis(payload[4], payload[5], scale));
    }

    private static double Axis(byte low, byte high, double scale)
    {
#if MUT_BIG_ENDIAN
        int raw = (low << 8) | high;
#else
        int raw = (high << 8) | low;
#endif
        double value = raw / 32768.0 * scale;
#if MUT_WRAP_STRICT_GREATER
        if (value > scale) value -= 2 * scale;
#else
        if (value >= scale) value -= 2 * scale;
#endif
        return value;
    }
}

public sealed class PacketAssembler
{
    private const int PacketLength = 11;
    private readonly byte[] _buffer = new byte[PacketLength];
    private int _count;

    public event Action<byte[]>? PacketReceived;

    public void Feed(byte[] data)
    {
#if MUT_RESET_EACH_FEED
        _count = 0;
#endif
        foreach (byte b in data)
        {
#if MUT_RESYNC_ON_HEADER
            if (b == 0x55) _count = 0;
#endif
            if (_count == 0 && b != 0x55) continue;
            _buffer[_count++] = b;
            if (_count < PacketLength) continue;
            _count = 0;
            if (!PacketValidator.IsValidChecksum(_buffer)) continue;
#if MUT_SHARED_EVENT_BUFFER
            PacketReceived?.Invoke(_buffer);
#else
            PacketReceived?.Invoke((byte[])_buffer.Clone());
#endif
        }
    }
}

public sealed class StationaryDetector
{
    private readonly int _windowSize;
    private readonly double _gyroThreshold;
    private readonly double _gravityReference;
    private readonly double _accelTolerance;
    private readonly Queue<(Vector3D Accel, Vector3D Gyro)> _window = new();

    public StationaryDetector(int windowSize,
                              double gyroThreshold = 2.0,
                              double gravityReference = 1.0,
                              double accelTolerance = 0.05)
    {
        _windowSize = windowSize;
        _gyroThreshold = gyroThreshold;
        _gravityReference = gravityReference;
        _accelTolerance = accelTolerance;
    }

    public void AddSample(Vector3D accel, Vector3D gyro)
    {
        _window.Enqueue((accel, gyro));
#if !MUT_UNBOUNDED_WINDOW
        while (_window.Count > _windowSize) _window.Dequeue();
#endif
    }

    public bool IsStationary
    {
        get
        {
#if MUT_STATIONARY_DURING_WARMUP
            if (_window.Count == 0) return false;
#else
            if (_window.Count < _windowSize) return false;
#endif
            foreach (var (a, g) in _window)
            {
#if MUT_SIGNED_GYRO
                if (g.X >= _gyroThreshold || g.Y >= _gyroThreshold || g.Z >= _gyroThreshold)
#else
                if (Math.Abs(g.X) >= _gyroThreshold || Math.Abs(g.Y) >= _gyroThreshold || Math.Abs(g.Z) >= _gyroThreshold)
#endif
                    return false;
#if MUT_AZ_ONLY
                double magnitude = Math.Abs(a.Z);
#else
                double magnitude = Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
#endif
                if (Math.Abs(magnitude - _gravityReference) > _accelTolerance) return false;
            }
            return true;
        }
    }
}
