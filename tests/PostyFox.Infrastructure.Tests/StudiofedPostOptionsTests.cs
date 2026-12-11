using System.Text.Json;
using PostyFox.Infrastructure.Persistence;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

/// <summary>
/// Studiofed's per-submission choices ship as an embedded resource, so a missing or malformed file
/// would otherwise only surface at boot. Wiring onto the descriptor is covered by ServiceEndpointsTests.
/// </summary>
public class StudiofedPostOptionsTests
{
    private const string FileName = "studiofed-post-options.schema.json";

    private static string[] Values(string field)
    {
        using var doc = JsonDocument.Parse(EmbeddedSchema.Load(FileName));
        return doc.RootElement.GetProperty(field).GetProperty("options")
            .EnumerateArray().Select(o => o.GetProperty("value").GetString()!).ToArray();
    }

    [Fact]
    public void Schema_loads_and_is_compacted()
    {
        var schema = EmbeddedSchema.Load(FileName);

        Assert.DoesNotContain('\n', schema);
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(schema).RootElement.ValueKind);
    }

    [Fact]
    public void Visibility_offers_the_non_public_choices_the_connector_accepts()
    {
        // public is the unset default; studiofed.ts accepts public, unlisted and followers.
        Assert.Equal(["unlisted", "followers"], Values("Visibility"));
    }

    [Fact]
    public void License_lists_every_studiofed_licence_code()
    {
        Assert.Equal(
            ["all-rights-reserved", "public-domain", "cc0", "cc-by", "cc-by-sa", "cc-by-nc", "cc-by-nc-sa", "cc-by-nd", "cc-by-nc-nd"],
            Values("License"));
    }
}
