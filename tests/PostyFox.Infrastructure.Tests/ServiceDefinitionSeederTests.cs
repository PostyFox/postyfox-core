using System.Text.Json;
using PostyFox.Infrastructure.Persistence;
using PostyFox.Infrastructure.Tests.Support;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class ServiceDefinitionSeederTests
{
    [Fact]
    public async Task Seed_populates_catalogue_and_is_idempotent()
    {
        using var db = new SqliteDb();

        await ServiceDefinitionSeeder.SeedAsync(db.Context, TestContext.Current.CancellationToken);
        var firstCount = db.Context.ServiceDefinitions.Count();
        Assert.Equal(ServiceDefinitionSeeder.Definitions.Length, firstCount);
        Assert.Contains(db.Context.ServiceDefinitions, s => s.Id == "DiscordWH");
        Assert.Contains(db.Context.ServiceDefinitions, s =>
            s.Id == "FurAffinity" && s.SecureConfigSchema == null);

        await ServiceDefinitionSeeder.SeedAsync(db.Context, TestContext.Current.CancellationToken); // run again
        Assert.Equal(firstCount, db.Context.ServiceDefinitions.Count());
    }

    /// <summary>
    /// FurAffinity's account holds nothing configurable: it authenticates from a handed-over browser
    /// session, and its submission choices belong to the post (see FurAffinityPostOptionsTests). The
    /// seeder re-writes schemas onto existing rows, so this is what an upgrade converges on.
    /// </summary>
    [Fact]
    public void FurAffinity_connector_has_no_account_settings()
    {
        var furAffinity = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "FurAffinity");

        Assert.Equal("{}", furAffinity.ConfigSchema);
        Assert.Null(furAffinity.SecureConfigSchema);
    }

    /// <summary>Same reasoning as FurAffinity's: see ToyhousePostOptionsTests for the per-upload choices.</summary>
    [Fact]
    public void Toyhouse_connector_has_no_account_settings()
    {
        var toyhouse = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "Toyhouse");

        Assert.Equal("{}", toyhouse.ConfigSchema);
        Assert.Null(toyhouse.SecureConfigSchema);
    }

    [Fact]
    public void X_connector_has_no_account_settings()
    {
        var x = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "X");

        Assert.Equal("{}", x.ConfigSchema);
        Assert.Null(x.SecureConfigSchema);
    }

    [Fact]
    public void Kofi_connector_has_no_account_settings()
    {
        var kofi = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "Kofi");

        Assert.Equal("{}", kofi.ConfigSchema);
        Assert.Null(kofi.SecureConfigSchema);
    }

    [Fact]
    public void Artconomy_connector_has_no_account_settings()
    {
        var artconomy = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "Artconomy");

        Assert.Equal("{}", artconomy.ConfigSchema);
        Assert.Null(artconomy.SecureConfigSchema);
    }

    [Fact]
    public void SoFurry_connector_has_no_account_settings()
    {
        var sofurry = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "SoFurry");

        Assert.Equal("{}", sofurry.ConfigSchema);
        Assert.Null(sofurry.SecureConfigSchema);
    }

    [Fact]
    public void DeviantArt_connector_has_no_account_settings()
    {
        var deviantart = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "DeviantArt");

        Assert.Equal("{}", deviantart.ConfigSchema);
        Assert.Null(deviantart.SecureConfigSchema);
    }

    [Fact]
    public void Inkbunny_connector_takes_a_username_and_a_password()
    {
        var inkbunny = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "Inkbunny");

        using var config = JsonDocument.Parse(inkbunny.ConfigSchema);
        Assert.True(config.RootElement.GetProperty("Username").GetProperty("required").GetBoolean());
        using var secure = JsonDocument.Parse(inkbunny.SecureConfigSchema!);
        var password = secure.RootElement.GetProperty("Password");
        Assert.Equal("password", password.GetProperty("type").GetString());
        Assert.True(password.GetProperty("required").GetBoolean());
    }

    [Fact]
    public void Studiofed_connector_takes_only_the_server_url()
    {
        var studiofed = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "Studiofed");

        using var config = JsonDocument.Parse(studiofed.ConfigSchema);
        var url = config.RootElement.GetProperty("InstanceUrl");
        Assert.Equal("url", url.GetProperty("type").GetString());
        Assert.True(url.GetProperty("required").GetBoolean());
        Assert.Null(studiofed.SecureConfigSchema); // tokens come from the connect flow
    }
}
