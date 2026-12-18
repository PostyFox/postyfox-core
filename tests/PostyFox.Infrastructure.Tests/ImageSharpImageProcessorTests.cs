using PostyFox.Application.Connectors;
using PostyFox.Infrastructure.Media;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class ImageSharpImageProcessorTests
{
    private static readonly ImageSharpImageProcessor Processor = new();

    private static byte[] MakeImage(int w, int h, string format, bool noisy = false)
    {
        using var img = new Image<Rgba32>(w, h);
        if (noisy)
        {
            // Deterministic pseudo-random pixels so JPEG can't trivially compress to a few bytes.
            img.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 0; x < row.Length; x++)
                    {
                        var v = (byte)((x * 31 + y * 17) ^ (x * y));
                        row[x] = new Rgba32(v, (byte)(v * 3), (byte)(v * 7), 255);
                    }
                }
            });
        }
        using var ms = new MemoryStream();
        if (format == "png") img.Save(ms, new PngEncoder());
        else img.Save(ms, new JpegEncoder { Quality = 95 });
        return ms.ToArray();
    }

    private static (int Width, int Height) Dimensions(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var info = Image.Identify(ms);
        return (info.Width, info.Height);
    }

    private static MediaSpec ImageOnly(int? maxW, int? maxH, long? maxBytes, params string[] allowed) =>
        new(new ImageSpec(maxW, maxH, maxBytes, allowed), new VideoSpec(null, null, null, null, []), null);

    [Fact]
    public async Task Oversized_image_is_downscaled_within_dimension_limits()
    {
        var source = new MediaContent("big.jpg", "image/jpeg", MakeImage(4000, 3000, "jpg", noisy: true));
        var spec = ImageOnly(2000, 2000, null, "image/jpeg");

        var result = await Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken);

        var (w, h) = Dimensions(result.Data);
        Assert.True(w <= 2000 && h <= 2000, $"got {w}x{h}");
        // Aspect ratio preserved (4:3).
        Assert.Equal(2000, w);
        Assert.Equal(1500, h);
    }

    [Fact]
    public async Task Small_image_is_not_enlarged()
    {
        var source = new MediaContent("small.png", "image/png", MakeImage(100, 80, "png"));
        var spec = ImageOnly(2000, 2000, null, "image/png");

        var result = await Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken);

        var (w, h) = Dimensions(result.Data);
        Assert.Equal(100, w);
        Assert.Equal(80, h);
    }

    [Fact]
    public async Task Oversized_bytes_are_reduced_under_the_budget()
    {
        var source = new MediaContent("big.jpg", "image/jpeg", MakeImage(2000, 2000, "jpg", noisy: true));
        var spec = ImageOnly(2000, 2000, 150_000, "image/jpeg");

        var result = await Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken);

        Assert.True(result.Data.LongLength <= 150_000, $"got {result.Data.LongLength} bytes");
    }

    [Fact]
    public async Task Unsupported_source_format_is_converted_to_an_allowed_one()
    {
        var source = new MediaContent("pic.png", "image/png", MakeImage(200, 200, "png"));
        var spec = ImageOnly(2000, 2000, null, "image/jpeg");

        var result = await Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken);

        Assert.Equal("image/jpeg", result.ContentType);
        Assert.EndsWith(".jpg", result.FileName);
    }

    [Fact]
    public async Task Non_image_content_passes_through_unchanged()
    {
        var bytes = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2d }; // "%PDF-"
        var source = new MediaContent("doc.pdf", "application/pdf", bytes);
        var spec = ImageOnly(100, 100, 10, "image/jpeg");

        var result = await Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken);

        Assert.Same(source, result);
    }

    [Fact]
    public async Task Image_that_cannot_fit_the_budget_throws()
    {
        var source = new MediaContent("big.jpg", "image/jpeg", MakeImage(2000, 2000, "jpg", noisy: true));
        var spec = ImageOnly(2000, 2000, 1, "image/jpeg"); // impossible budget

        await Assert.ThrowsAsync<InvalidOperationException>(() => Processor.NormalizeAsync(source, spec, TestContext.Current.CancellationToken));
    }

    private static readonly MediaSpec RangeSpec =
        new(new ImageSpec(2560, 2560, null, ["image/jpeg", "image/png"], 0.05, 20), new VideoSpec(null, null, null, null, []), null);

    [Theory]
    [InlineData(100, 3000)]
    [InlineData(3000, 100)]
    public async Task Padding_brings_an_out_of_range_image_inside_the_aspect_range(int w, int h)
    {
        var source = new MediaContent("strip.jpg", "image/jpeg", MakeImage(w, h, "jpg"), Framing: new MediaFraming(MediaFramingMode.Pad));

        var result = await Processor.NormalizeAsync(source, RangeSpec, TestContext.Current.CancellationToken);

        using var img = Image.Load<Rgba32>(result.Data);
        Assert.InRange(img.Width / (double)img.Height, 0.05, 20);
        // "Transparent" on a format with no alpha is white, not black.
        Assert.True(img[0, 0].R > 240, $"corner was {img[0, 0]}");
    }

    [Fact]
    public async Task Padding_extends_to_the_chosen_shape()
    {
        var source = new MediaContent("strip.png", "image/png", MakeImage(100, 3000, "png"),
            Framing: new MediaFraming(MediaFramingMode.Pad, "#000000", AspectRatio: 0.5));

        var result = await Processor.NormalizeAsync(source, new MediaSpec(RangeSpec.Image with { MaxWidth = null, MaxHeight = null }, RangeSpec.Video), TestContext.Current.CancellationToken);

        Assert.Equal((1500, 3000), Dimensions(result.Data));
    }

    [Fact]
    public async Task An_in_range_image_is_left_alone_even_when_framed()
    {
        var framing = new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0, 0, 0.5, 1));
        var source = new MediaContent("ok.png", "image/png", MakeImage(400, 200, "png"), Framing: framing);

        var result = await Processor.NormalizeAsync(source, RangeSpec, TestContext.Current.CancellationToken);

        Assert.Equal((400, 200), Dimensions(result.Data));
    }

    [Fact]
    public async Task Cropping_cuts_an_out_of_range_image_to_the_region()
    {
        var framing = new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0, 0.25, 1, 0.5));
        var source = new MediaContent("strip.png", "image/png", MakeImage(100, 2400, "png"), Framing: framing);

        var result = await Processor.NormalizeAsync(source, RangeSpec, TestContext.Current.CancellationToken);

        Assert.Equal((100, 1200), Dimensions(result.Data));
    }

    [Fact]
    public async Task An_out_of_range_image_without_framing_is_refused()
    {
        var source = new MediaContent("strip.png", "image/png", MakeImage(100, 3000, "png"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Processor.NormalizeAsync(source, RangeSpec, TestContext.Current.CancellationToken));
        Assert.Contains("choose pad or crop", ex.Message);
    }

    [Theory]
    [InlineData(1, 40, 20)]
    [InlineData(6, 20, 40)]
    public async Task Measurer_reports_upright_dimensions(int orientation, int width, int height)
    {
        using var img = new Image<Rgba32>(40, 20);
        var exif = new SixLabors.ImageSharp.Metadata.Profiles.Exif.ExifProfile();
        exif.SetValue(SixLabors.ImageSharp.Metadata.Profiles.Exif.ExifTag.Orientation, (ushort)orientation);
        img.Metadata.ExifProfile = exif;
        using var ms = new MemoryStream();
        img.Save(ms, new JpegEncoder());
        ms.Position = 0;

        var result = await new ImageSharpImageMeasurer().MeasureAsync(ms, TestContext.Current.CancellationToken);

        Assert.Equal(new PostyFox.Application.Abstractions.ImageDimensions(width, height), result);
    }

    [Fact]
    public async Task Measurer_returns_null_for_content_that_is_not_an_image()
    {
        using var ms = new MemoryStream("not an image"u8.ToArray());
        Assert.Null(await new ImageSharpImageMeasurer().MeasureAsync(ms, TestContext.Current.CancellationToken));
    }
}
