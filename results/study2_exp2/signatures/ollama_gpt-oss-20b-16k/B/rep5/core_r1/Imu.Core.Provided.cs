// Existing Imu.Core code that the Experiment 2 harness gives to the models under
// test. Identical to PacketValidator and PacketAssembler in
// src/Imu.Core/ImuCore.cs with every MUT_* switch removed, so it has exactly the
// Experiment 1 behaviour.
using System;

namespace Imu.Core;

public static class PacketValidator
{
    public static bool IsValidChecksum(byte[] packet)
    {
        int sum = 0;
        for (int i = 0; i < 10; i++) sum += packet[i];
        return (sum & 0xFF) == packet[10];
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
        foreach (byte b in data)
        {
            if (_count == 0 && b != 0x55) continue;
            _buffer[_count++] = b;
            if (_count < PacketLength) continue;
            _count = 0;
            if (!PacketValidator.IsValidChecksum(_buffer)) continue;
            PacketReceived?.Invoke((byte[])_buffer.Clone());
        }
    }
}
