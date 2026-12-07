using System.Text.Json;
using PostyFox.Infrastructure.Persistence;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

/// <summary>
/// Inkbunny's per-submission choices ship as an embedded resource, so a missing or malformed file
/// would otherwise only surface at boot. Wiring onto the descriptor is covered by ServiceEndpointsTests.
/// </summary>
public class InkbunnyPostOptionsTests
{
    private const string FileName = "inkbunny-post-options.schema.json";

    [Fact]
    public void Schema_loads_and_is_compacted()
    {
        var schema = EmbeddedSchema.Load(FileName);

        Assert.DoesNotContain('\n', schema);
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(schema).RootElement.ValueKind);
    }

    [Theory]
    [InlineData("Nudity", "true")]
    [InlineData("Violence", "true")]
    [InlineData("SexualThemes", "true")]
    [InlineData("StrongViolence", "true")]
    [InlineData("Scraps", "true")]
    [InlineData("NotifyWatchers", "false")]
    [InlineData("FriendsOnly", "true")]
    [InlineData("BlockGuests", "true")]
    public void Each_option_offers_only_the_non_default_choice(string field, string value)
    {
        using var doc = JsonDocument.Parse(EmbeddedSchema.Load(FileName));

        var values = doc.RootElement.GetProperty(field).GetProperty("options")
            .EnumerateArray().Select(o => o.GetProperty("value").GetString());

        Assert.Equal([value], values);
    }

    [Fact]
    public void Type_lists_only_image_types_the_connector_accepts()
    {
        using var doc = JsonDocument.Parse(EmbeddedSchema.Load(FileName));

        var values = doc.RootElement.GetProperty("Type").GetProperty("options")
            .EnumerateArray().Select(o => o.GetProperty("value").GetString());

        // 1 (Picture/Pinup) is the unset default; the Node connector accepts 1-5, 13 and 14.
        Assert.Equal(["2", "3", "4", "5", "13", "14"], values);
    }
}
