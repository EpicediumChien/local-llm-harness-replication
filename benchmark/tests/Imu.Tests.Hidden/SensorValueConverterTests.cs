namespace Imu.Tests.Hidden;

using Imu.Core;
using Xunit;

public class SensorValueConverterTests
{
    public static TheoryData<byte[], PacketType, Vector3D> HiddenConversionVectors => new()
    {
        // Gyroscope vectors
        { new byte[] { 0, 0, 0, 0, 0, 0 }, PacketType.Gyroscope, new Vector3D(0.0, 0.0, 0.0) },
        { new byte[] { 8, 16, 208, 253, 154, 254 }, PacketType.Gyroscope, new Vector3D(250.48828125, -34.1796875, -21.8505859375) },
        { new byte[] { 5, 9, 94, 254, 34, 1 }, PacketType.Gyroscope, new Vector3D(140.93017578125, -25.5126953125, 17.7001953125) },
        { new byte[] { 187, 241, 37, 4, 97, 0 }, PacketType.Gyroscope, new Vector3D(-222.96142578125, 64.75830078125, 5.92041015625) },
        { new byte[] { 63, 243, 51, 254, 234, 1 }, PacketType.Gyroscope, new Vector3D(-199.27978515625, -28.13720703125, 29.9072265625) },
        { new byte[] { 237, 9, 117, 253, 117, 255 }, PacketType.Gyroscope, new Vector3D(155.09033203125, -39.73388671875, -8.48388671875) },
        { new byte[] { 173, 241, 66, 1, 129, 3 }, PacketType.Gyroscope, new Vector3D(-223.81591796875, 19.6533203125, 54.74853515625) },
        { new byte[] { 78, 13, 173, 2, 190, 252 }, PacketType.Gyroscope, new Vector3D(207.8857421875, 41.80908203125, -50.9033203125) },
        { new byte[] { 101, 7, 237, 253, 70, 254 }, PacketType.Gyroscope, new Vector3D(115.53955078125, -32.40966796875, -26.9775390625) },
        { new byte[] { 32, 254, 248, 255, 169, 0 }, PacketType.Gyroscope, new Vector3D(-29.296875, -0.48828125, 10.31494140625) },
        { new byte[] { 152, 10, 101, 252, 92, 248 }, PacketType.Gyroscope, new Vector3D(165.52734375, -56.33544921875, -119.384765625) },
        { new byte[] { 211, 255, 20, 0, 189, 0 }, PacketType.Gyroscope, new Vector3D(-2.74658203125, 1.220703125, 11.53564453125) },
        { new byte[] { 119, 250, 142, 4, 119, 3 }, PacketType.Gyroscope, new Vector3D(-86.48681640625, 71.1669921875, 54.13818359375) },
        { new byte[] { 160, 255, 21, 252, 54, 1 }, PacketType.Gyroscope, new Vector3D(-5.859375, -61.21826171875, 18.9208984375) },
        { new byte[] { 124, 0, 207, 252, 207, 254 }, PacketType.Gyroscope, new Vector3D(7.568359375, -49.86572265625, -18.61572265625) },

        // Angle vectors
        { new byte[] { 82, 0, 220, 255, 168, 222 }, PacketType.Angle, new Vector3D(0.450439453125, -0.19775390625, -46.8896484375) },
        { new byte[] { 120, 251, 167, 253, 211, 221 }, PacketType.Angle, new Vector3D(-6.3720703125, -3.3013916015625, -48.0596923828125) },
        { new byte[] { 146, 238, 32, 247, 174, 215 }, PacketType.Angle, new Vector3D(-24.510498046875, -12.48046875, -56.700439453125) },
        { new byte[] { 145, 222, 206, 243, 197, 217 }, PacketType.Angle, new Vector3D(-47.0159912109375, -17.149658203125, -53.7615966796875) },
        { new byte[] { 191, 208, 102, 248, 229, 220 }, PacketType.Angle, new Vector3D(-66.4508056640625, -10.689697265625, -49.3670654296875) },
        { new byte[] { 32, 193, 219, 254, 124, 217 }, PacketType.Angle, new Vector3D(-88.41796875, -1.6094970703125, -54.16259765625) },
        { new byte[] { 57, 248, 200, 239, 139, 215 }, PacketType.Angle, new Vector3D(-10.9368896484375, -22.8076171875, -56.8927001953125) },
        { new byte[] { 179, 215, 31, 242, 3, 215 }, PacketType.Angle, new Vector3D(-56.6729736328125, -19.5172119140625, -57.6397705078125) },
        { new byte[] { 122, 204, 140, 245, 80, 220 }, PacketType.Angle, new Vector3D(-72.454833984375, -14.69970703125, -50.185546875) },
        { new byte[] { 153, 198, 220, 246, 85, 226 }, PacketType.Angle, new Vector3D(-80.7220458984375, -12.85400390625, -41.7205810546875) },
        { new byte[] { 50, 205, 43, 250, 175, 219 }, PacketType.Angle, new Vector3D(-71.444091796875, -8.2012939453125, -51.0699462890625) },
        { new byte[] { 152, 184, 2, 3, 164, 213 }, PacketType.Angle, new Vector3D(-100.4150390625, 4.229736328125, -59.56787109375) },
        { new byte[] { 154, 198, 207, 255, 74, 214 }, PacketType.Angle, new Vector3D(-80.716552734375, -0.2691650390625, -58.656005859375) },
        { new byte[] { 86, 183, 243, 11, 206, 219 }, PacketType.Angle, new Vector3D(-102.183837890625, 16.8035888671875, -50.899658203125) },
        { new byte[] { 108, 205, 218, 0, 131, 218 }, PacketType.Angle, new Vector3D(-71.12548828125, 1.197509765625, -52.7178955078125) }
    };

    [Theory]
    [MemberData(nameof(HiddenConversionVectors))]
    public void Convert_HiddenGyroAndAngleVectors_MatchesExpected(byte[] payload, PacketType type, Vector3D expected)
    {
        Vector3D actual = SensorConverter.Convert(payload, type);

        Assert.Equal(expected.X, actual.X, precision: 3);
        Assert.Equal(expected.Y, actual.Y, precision: 3);
        Assert.Equal(expected.Z, actual.Z, precision: 3);
    }
}