namespace Imu.Tests.Hidden;

using Imu.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

public class PacketAssemblerTests
{
    private static byte[] ParseHex(string hex) =>
        hex.Split(' ', StringSplitOptions.RemoveEmptyEntries)
           .Select(b => Convert.ToByte(b, 16))
           .ToArray();

    // Collects the packets raised through PacketReceived during one Feed() call.
    private static List<byte[]> FeedAndCollect(PacketAssembler assembler, byte[] data)
    {
        var packets = new List<byte[]>();
        void OnPacket(byte[] packet) => packets.Add(packet);
        assembler.PacketReceived += OnPacket;
        try { assembler.Feed(data); }
        finally { assembler.PacketReceived -= OnPacket; }
        return packets;
    }

    // AC4-3: A single valid packet split across two Feed() calls
    [Theory]
    [InlineData(1)]  // Split right after header byte 0x55
    [InlineData(2)]  // Split after type byte
    [InlineData(5)]  // Split inside payload
    [InlineData(10)] // Split before checksum byte
    public void Feed_PacketSplitAcrossTwoCalls_AssemblesPacketOnSecondCall(int splitIndex)
    {
        var assembler = new PacketAssembler();
        byte[] fullPacket = ParseHex("55 52 02 00 00 00 00 00 DE 0A 91");

        byte[] chunk1 = fullPacket.Take(splitIndex).ToArray();
        byte[] chunk2 = fullPacket.Skip(splitIndex).ToArray();

        // First call should yield no complete packet
        List<byte[]> result1 = FeedAndCollect(assembler, chunk1);
        Assert.Empty(result1);

        // Second call should complete and yield the packet
        List<byte[]> result2 = FeedAndCollect(assembler, chunk2);
        Assert.Single(result2);
        Assert.Equal(fullPacket, result2[0]);
    }
}