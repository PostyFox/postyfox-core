using PostyFox.Application.Connectors;
using Xunit;

namespace PostyFox.Application.Tests;

public class MediaFramingValidationTests
{
    private static MediaRef With(MediaFraming? framing) => new("media", "u1/a/pic.png", "image/png", Framing: framing);

    public static TheoryData<MediaFraming?, bool> Cases => new()
    {
        { null, true },
        { new MediaFraming(MediaFramingMode.Pad), true },
        { new MediaFraming(MediaFramingMode.Pad, "#a1B2c3"), true },
        { new MediaFraming(MediaFramingMode.Pad, AspectRatio: 1.5), true },
        { new MediaFraming(MediaFramingMode.Pad, AspectRatio: 0), false },
        { new MediaFraming(MediaFramingMode.Pad, AspectRatio: 1000), false },
        { new MediaFraming(MediaFramingMode.Pad, "red"), false },
        { new MediaFraming(MediaFramingMode.Pad, "#abc"), false },
        { new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0, 0, 1, 1)), true },
        { new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0.25, 0.1, 0.5, 0.8)), true },
        { new MediaFraming(MediaFramingMode.Crop), false },
        { new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(-0.1, 0, 0.5, 0.5)), false },
        { new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0, 0, 0, 0.5)), false },
        { new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0.6, 0, 0.6, 1)), false },
        { new MediaFraming((MediaFramingMode)7), false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void HasValidFraming_accepts_only_well_formed_choices(MediaFraming? framing, bool expected) =>
        Assert.Equal(expected, With(framing).HasValidFraming());

    [Theory]
    [InlineData(0, 1, true)]
    [InlineData(0.5, 0.5, true)]
    [InlineData(-0.01, 0.5, false)]
    [InlineData(0.5, 1.01, false)]
    public void HasValidFocalPoint_accepts_only_points_inside_the_image(double x, double y, bool expected) =>
        Assert.Equal(expected, (With(null) with { FocalPoint = new FocalPoint(x, y) }).HasValidFocalPoint());

    [Theory]
    [InlineData("u1/a/pic..final.png", true)]
    [InlineData("u1/../u2/pic.png", false)]
    [InlineData("u2/a/pic.png", false)]
    public void IsOwnedBy_accepts_only_keys_under_the_users_prefix(string key, bool expected) =>
        Assert.Equal(expected, (With(null) with { Key = key }).IsOwnedBy("u1"));
}
