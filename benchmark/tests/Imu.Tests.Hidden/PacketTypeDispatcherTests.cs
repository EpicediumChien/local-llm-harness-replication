namespace Imu.Tests.Hidden;

using Imu.Core;
using Xunit;

public class PacketTypeDispatcherTests
{
    [Theory]
    [InlineData(0x53, PacketType.Angle)]
    [InlineData(0x54, PacketType.Unknown)] // Undocumented real hardware packet (magnetometer)
    [InlineData(0x00, PacketType.Unknown)] // Synthetic lower bound
    [InlineData(0xFF, PacketType.Unknown)] // Synthetic upper bound
    public void Classify_HiddenAndBoundaryTypes_ReturnsExpectedWithoutThrowing(byte typeByte, PacketType expected)
    {
        PacketType actual = PacketClassifier.Classify(typeByte);
        Assert.Equal(expected, actual);
    }
}