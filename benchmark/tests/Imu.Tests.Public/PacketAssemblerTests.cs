namespace Imu.Tests.Public;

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

    // AC4-1: Exactly one complete valid packet in a single Feed() call
    [Fact]
    public void Feed_SingleCompleteValidPacket_ReturnsExactlyOnePacket()
    {
        var assembler = new PacketAssembler();
        byte[] packet = ParseHex("55 51 FD FF FC FF FC 07 D4 0A 7E");

        List<byte[]> result = FeedAndCollect(assembler, packet);

        Assert.Single(result);
        Assert.Equal(packet, result[0]);
    }

    // AC4-2: Multiple consecutive packets with noise bytes in a single Feed() call
    [Fact]
    public void Feed_MultiplePacketsWithNoise_ReturnsAllValidPacketsInOrder()
    {
        var assembler = new PacketAssembler();

        byte[] packet1 = ParseHex("55 51 FD FF FC FF FC 07 D4 0A 7E");
        byte[] packet2 = ParseHex("55 53 52 00 DC FF A8 DE FB 46 9C");
        byte[] noiseLeading = new byte[] { 0x00, 0x12, 0xAA };
        byte[] noiseInterleaved = new byte[] { 0xFF, 0x7E };
        byte[] noiseTrailing = new byte[] { 0x11, 0x22, 0x33 };

        byte[] stream = noiseLeading
            .Concat(packet1)
            .Concat(noiseInterleaved)
            .Concat(packet2)
            .Concat(noiseTrailing)
            .ToArray();

        List<byte[]> result = FeedAndCollect(assembler, stream);

        Assert.Equal(2, result.Count);
        Assert.Equal(packet1, result[0]);
        Assert.Equal(packet2, result[1]);
    }

    // AC4-1 / AC4-2: Packet with 0x55 inside payload is delivered intact (D2)
    [Fact]
    public void Feed_PacketWith0x55InPayload_DeliveredIntact()
    {
        var assembler = new PacketAssembler();
        byte[] packet = ParseHex("55 52 55 00 10 55 F0 FF 12 0A 6C");

        List<byte[]> result = FeedAndCollect(assembler, packet);

        Assert.Single(result);
        Assert.Equal(packet, result[0]);
    }
}