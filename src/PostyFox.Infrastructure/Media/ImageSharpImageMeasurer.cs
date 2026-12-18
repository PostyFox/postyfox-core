using PostyFox.Application.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;

namespace PostyFox.Infrastructure.Media;

public sealed class ImageSharpImageMeasurer : IImageMeasurer
{
    public async Task<ImageDimensions?> MeasureAsync(Stream content, CancellationToken ct = default)
    {
        try
        {
            var info = await Image.IdentifyAsync(content, ct);
            // EXIF orientations 5-8 rotate by 90°, swapping the stored dimensions.
            var rotated = info.Metadata.ExifProfile is { } exif
                && exif.TryGetValue(ExifTag.Orientation, out var orientation)
                && orientation.Value is >= 5 and <= 8;
            return rotated
                ? new ImageDimensions(info.Height, info.Width)
                : new ImageDimensions(info.Width, info.Height);
        }
        catch (ImageFormatException) { return null; }
    }
}
