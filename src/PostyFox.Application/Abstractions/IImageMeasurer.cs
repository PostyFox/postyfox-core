namespace PostyFox.Application.Abstractions;

/// <summary>An image's pixel size once its EXIF orientation is applied.</summary>
public sealed record ImageDimensions(int Width, int Height)
{
    private const string WidthKey = "image-width";
    private const string HeightKey = "image-height";

    /// <summary>Object-store metadata recording these dimensions with the uploaded image.</summary>
    public IReadOnlyDictionary<string, string> ToMetadata() => new Dictionary<string, string>
    {
        [WidthKey] = Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
        [HeightKey] = Height.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Reads back <see cref="ToMetadata"/>; null when absent (media uploaded before it was recorded).</summary>
    public static ImageDimensions? FromMetadata(IReadOnlyDictionary<string, string> metadata) =>
        metadata.TryGetValue(WidthKey, out var w) && int.TryParse(w, out var width) && width > 0
        && metadata.TryGetValue(HeightKey, out var h) && int.TryParse(h, out var height) && height > 0
            ? new ImageDimensions(width, height)
            : null;
}

/// <summary>Reads an image's dimensions from its header, without decoding the pixels.</summary>
public interface IImageMeasurer
{
    /// <summary>The upright dimensions, or null when the content isn't a supported image.</summary>
    Task<ImageDimensions?> MeasureAsync(Stream content, CancellationToken ct = default);
}
