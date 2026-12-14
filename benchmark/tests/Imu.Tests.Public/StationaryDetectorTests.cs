namespace Imu.Tests.Public;

using Imu.Core;
using System.Collections.Generic;
using Xunit;

public class StationaryDetectorTests
{
    // Feeds samples one at a time and records IsStationary after each one.
    private static IReadOnlyList<bool> Evaluate(IEnumerable<(Vector3D Accel, Vector3D Gyro)> samples, int window)
    {
        var detector = new StationaryDetector(window);
        var flags = new List<bool>();
        foreach (var (accel, gyro) in samples)
        {
            detector.AddSample(accel, gyro);
            flags.Add(detector.IsStationary);
        }
        return flags;
    }

    [Fact]
    public void Evaluate_First20SamplesWorkedExample_FollowsStartupWindowAndStationaryRules()
    {
        const int window = 5;

        // Worked example: First 20 samples from real hardware stationary sequence
        var samples = new (Vector3D Acc, Vector3D Gyro)[]
        {
            (new Vector3D(-0.001953125, 0.0, 0.998046875), new Vector3D(0.0, 0.0, 0.0)),         // Index 0
            (new Vector3D(-0.001953125, -0.001953125, 0.99462890625), new Vector3D(0.0, 0.0, 0.0)), // Index 1
            (new Vector3D(-0.00048828125, -0.00390625, 0.9970703125), new Vector3D(0.0, 0.0, 0.0)), // Index 2
            (new Vector3D(-0.00244140625, -0.0029296875, 0.99609375), new Vector3D(0.0, 0.0, 0.0)), // Index 3
            (new Vector3D(-0.0009765625, -0.0048828125, 0.9970703125), new Vector3D(0.0, 0.0, 0.0)), // Index 4 (window full)
            (new Vector3D(-0.0009765625, -0.00732421875, 0.99853515625), new Vector3D(0.0, 0.0, 0.0)), // Index 5
            (new Vector3D(-0.001953125, -0.001953125, 0.9970703125), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00146484375, -0.00537109375, 0.998046875), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00341796875, -0.0029296875, 0.99853515625), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.0009765625, 0.0, 0.998046875), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00390625, -0.00244140625, 1.00048828125), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.001953125, 0.0, 0.9990234375), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00341796875, -0.0009765625, 0.9990234375), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.0009765625, -0.00146484375, 0.99853515625), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.0029296875, -0.00146484375, 0.9970703125), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00146484375, -0.001953125, 0.998046875), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.0029296875, -0.001953125, 0.9951171875), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.001953125, 0.0, 0.998046875), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.00244140625, -0.001953125, 0.99755859375), new Vector3D(0.0, 0.0, 0.0)),
            (new Vector3D(-0.001953125, 0.0, 0.9990234375), new Vector3D(0.0, 0.0, 0.0))          // Index 19
        };

        bool[] expected = new bool[]
        {
            // First 4 samples (< window=5) must be false per AC5-4
            false, false, false, false,
            // Indices 4..19 satisfy |gyro| < 2.0 and |acc| in [0.95, 1.05]
            true, true, true, true, true, true, true, true, true, true, true, true, true, true, true, true
        };

        IReadOnlyList<bool> actual = Evaluate(samples, window);

        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], actual[i]);
        }
    }
}