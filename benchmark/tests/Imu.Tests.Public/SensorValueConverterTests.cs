namespace Imu.Tests.Public;

using Imu.Core;
using Xunit;

public class SensorValueConverterTests
{
    public static TheoryData<byte[], PacketType, Vector3D> PublicConversionVectors => new()
    {
        { new byte[] { 252, 255, 0, 0, 252, 7 }, PacketType.Acceleration, new Vector3D(-0.001953125, 0.0, 0.998046875) },
        { new byte[] { 250, 255, 0, 0, 253, 7 }, PacketType.Acceleration, new Vector3D(-0.0029296875, 0.0, 0.99853515625) },
        { new byte[] { 255, 255, 0, 0, 247, 7 }, PacketType.Acceleration, new Vector3D(-0.00048828125, 0.0, 0.99560546875) },
        { new byte[] { 254, 255, 253, 255, 1, 8 }, PacketType.Acceleration, new Vector3D(-0.0009765625, -0.00146484375, 1.00048828125) },
        { new byte[] { 1, 0, 249, 255, 252, 7 }, PacketType.Acceleration, new Vector3D(0.00048828125, -0.00341796875, 0.998046875) },
        { new byte[] { 96, 255, 178, 255, 25, 9 }, PacketType.Acceleration, new Vector3D(-0.078125, -0.0380859375, 1.13720703125) },
        { new byte[] { 159, 2, 142, 255, 245, 7 }, PacketType.Acceleration, new Vector3D(0.32763671875, -0.0556640625, 0.99462890625) },
        { new byte[] { 234, 1, 223, 248, 150, 2 }, PacketType.Acceleration, new Vector3D(0.2392578125, -0.89111328125, 0.3232421875) },
        { new byte[] { 54, 0, 101, 247, 141, 254 }, PacketType.Acceleration, new Vector3D(0.0263671875, -1.07568359375, -0.18115234375) },
        { new byte[] { 99, 3, 187, 251, 79, 5 }, PacketType.Acceleration, new Vector3D(0.42333984375, -0.53369140625, 0.66357421875) },
        { new byte[] { 184, 0, 195, 247, 54, 255 }, PacketType.Acceleration, new Vector3D(0.08984375, -1.02978515625, -0.0986328125) },
        { new byte[] { 17, 4, 32, 250, 158, 4 }, PacketType.Acceleration, new Vector3D(0.50830078125, -0.734375, 0.5771484375) },
        { new byte[] { 229, 2, 221, 250, 47, 4 }, PacketType.Acceleration, new Vector3D(0.36181640625, -0.64208984375, 0.52294921875) },
        { new byte[] { 203, 254, 171, 246, 69, 255 }, PacketType.Acceleration, new Vector3D(-0.15087890625, -1.16650390625, -0.09130859375) },
        { new byte[] { 31, 0, 172, 248, 198, 1 }, PacketType.Acceleration, new Vector3D(0.01513671875, -0.916015625, 0.2216796875) }
    };

    [Theory]
    [MemberData(nameof(PublicConversionVectors))]
    public void Convert_PublicVectors_ReturnsExpectedWithinTolerance(byte[] payload, PacketType type, Vector3D expected)
    {
        Vector3D actual = SensorConverter.Convert(payload, type);

        Assert.Equal(expected.X, actual.X, precision: 3);
        Assert.Equal(expected.Y, actual.Y, precision: 3);
        Assert.Equal(expected.Z, actual.Z, precision: 3);
    }
}