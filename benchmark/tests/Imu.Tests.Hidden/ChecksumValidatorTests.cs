namespace Imu.Tests.Hidden;

using Imu.Core;
using System;
using System.Linq;
using Xunit;

public class ChecksumValidatorTests
{
    private static byte[] ParseHex(string hex) =>
        hex.Split(' ', StringSplitOptions.RemoveEmptyEntries)
           .Select(b => Convert.ToByte(b, 16))
           .ToArray();

    public static TheoryData<string, bool> HiddenChecksumVectors => new()
    {
        // Real hardware valid packets
        { "55 51 FD FF 00 00 FB 07 D8 0A 86", true },
        { "55 51 FD FF FC FF FB 07 D8 0A 81", true },
        { "55 51 FD FF 00 00 FC 07 D9 0A 88", true },
        { "55 52 02 00 00 00 00 00 DE 0A 91", true },
        { "55 51 FE FF FD FF FA 07 DC 0A 86", true },
        { "55 51 00 00 FC FF FE 07 DB 0A 8B", true },
        { "55 51 FF FF 02 00 FF 07 DC 0A 92", true },
        // Tampered checksum (last byte 9C -> 9D)
        { "55 53 52 00 DC FF A8 DE FB 46 9D", false },
        // Synthetic boundary cases (replaced 0x00*11 to maintain zero public/hidden overlap)
        { "01 01 01 01 01 01 01 01 01 01 0A", true },
        { "FF FF FF FF FF FF FF FF FF FF FF", false }
    };

    [Theory]
    [MemberData(nameof(HiddenChecksumVectors))]
    public void IsValid_HiddenVectors_MatchesExpected(string rawHex, bool expected)
    {
        byte[] packet = ParseHex(rawHex);
        bool actual = PacketValidator.IsValidChecksum(packet);
        Assert.Equal(expected, actual);
    }
}