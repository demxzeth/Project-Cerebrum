using Cerebrum.Core.Contracts;
using Xunit;

namespace Cerebrum.Tests;

public sealed class SpatialVoiceAttenuationTests
{
    [Theory]
    [InlineData(-1f, 3f, 25f, 1f)]
    [InlineData(0f, 3f, 25f, 1f)]
    [InlineData(3f, 3f, 25f, 1f)]
    [InlineData(10f, 3f, 25f, 0.4649f)]
    [InlineData(14f, 3f, 25f, 0.25f)]
    [InlineData(15f, 3f, 25f, 0.2066f)]
    [InlineData(20f, 3f, 25f, 0.0517f)]
    [InlineData(25f, 3f, 25f, 0f)]
    [InlineData(40f, 3f, 25f, 0f)]
    public void ComputeVolume_FollowsExpectedQuadraticAttenuationCurve(
        float distanceMeters,
        float fullVolumeRadius,
        float maxRadius,
        float expected)
    {
        float actual = SpatialVoiceAttenuation.ComputeVolume(distanceMeters, fullVolumeRadius, maxRadius);
        Assert.Equal(expected, actual, precision: 3);
    }

    [Theory]
    [InlineData(0f, 0f, 0f, 1200f, 0f, true, "С • 12 м")]
    [InlineData(0f, 0f, 0f, 1200f, 0f, false, "N • 12m")]
    [InlineData(0f, 0f, 0f, 1000f, 1000f, true, "СВ • 14 м")]
    [InlineData(0f, 0f, 0f, 0f, 0f, true, "0 м")]
    public void FormatCompassAndDistance_ConvertsUeCentimetersToMeters(
        float playerX,
        float playerY,
        float playerYawDeg,
        float targetX,
        float targetY,
        bool russian,
        string expected)
    {
        string actual = SpatialVoiceAttenuation.FormatCompassAndDistance(playerX, playerY, playerYawDeg, targetX, targetY, russian);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ComputeVolume_HandlesInvalidAndDegenerateInputsSafely()
    {
        Assert.Equal(1f, SpatialVoiceAttenuation.ComputeVolume(float.NaN, 3f, 25f));
        Assert.Equal(1f, SpatialVoiceAttenuation.ComputeVolume(float.PositiveInfinity, 3f, 25f));
        Assert.Equal(0f, SpatialVoiceAttenuation.ComputeVolume(10f, 5f, 5f));
        Assert.Equal(1f, SpatialVoiceAttenuation.ComputeVolume(10f, 10f, 5f));
        Assert.Equal(0f, SpatialVoiceAttenuation.ComputeVolume(11f, 10f, 5f));
    }

    [Theory]
    [InlineData(0f, 0f, 0f, 10f, 0f, 0f)]     // straight ahead
    [InlineData(0f, 0f, 0f, 0f, 10f, 1f)]     // directly right (+Y when yaw=0)
    [InlineData(0f, 0f, 0f, 0f, -10f, -1f)]   // directly left (-Y when yaw=0)
    [InlineData(0f, 0f, 90f, -10f, 0f, 1f)]   // directly right (-X when yaw=90)
    [InlineData(0f, 0f, 0f, 0f, 0f, 0f)]      // same position
    public void ComputeStereoPan_ComputesExpectedLeftRightPan(
        float playerX,
        float playerY,
        float playerYawDeg,
        float npcX,
        float npcY,
        float expectedPan)
    {
        float pan = SpatialVoiceAttenuation.ComputeStereoPan(playerX, playerY, playerYawDeg, npcX, npcY);
        Assert.Equal(expectedPan, pan, precision: 3);
    }
}
