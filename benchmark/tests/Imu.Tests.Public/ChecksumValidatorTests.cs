namespace Imu.Tests.Public;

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

    public static TheoryData<string, bool> PublicChecksumVectors => new()
    {
        // Vector 1: Angle packet (real_hardware)
        { "55 53 52 00 DC FF A8 DE FB 46 9C", true },
        // Vector 2: Acceleration packet (real_hardware)
        { "55 51 FD FF FC FF FC 07 D4 0A 7E", true },
        // Vector 3: Acceleration packet with zeros (real_hardware)
        { "55 51 00 00 00 00 FB 07 D8 0A 8A", true },
        // Vector 4: Non-0x55 header with valid checksum (D1)
        { "AA 51 00 00 00 00 FB 07 D8 0A DF", true },
        // Vector 5: Boundary packet with all zero bytes (D1)
        { "00 00 00 00 00 00 00 00 00 00 00", true }
    };

    [Theory]
    [MemberData(nameof(PublicChecksumVectors))]
    public void IsValid_PublicVectors_ReturnsExpected(string rawHex, bool expected)
    {
        byte[] packet = ParseHex(rawHex);
        bool actual = PacketValidator.IsValidChecksum(packet);
        Assert.Equal(expected, actual);
    }
}