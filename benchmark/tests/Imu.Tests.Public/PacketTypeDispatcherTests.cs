namespace Imu.Tests.Public;

using Imu.Core;
using Xunit;

public class PacketTypeDispatcherTests
{
    [Theory]
    [InlineData(0x51, PacketType.Acceleration)]
    [InlineData(0x52, PacketType.Gyroscope)]
    public void Classify_KnownPublicTypes_ReturnsCorrectType(byte typeByte, PacketType expected)
    {
        PacketType actual = PacketClassifier.Classify(typeByte);
        Assert.Equal(expected, actual);
    }
}