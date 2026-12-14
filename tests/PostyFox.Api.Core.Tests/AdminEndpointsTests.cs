using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Api.Core.Tests.Support;
using PostyFox.Application.Services;
using Xunit;

namespace PostyFox.Api.Core.Tests;

public class AdminEndpointsTests
{
    [Fact]
    public async Task Operational_secrets_require_the_admin_role()
    {
        using var factory = new CustomWebApplicationFactory();
        using var client = factory.CreateClient();

        var access = await client.GetAsync("/api/admin/access", TestContext.Current.CancellationToken);
        var response = await client.GetAsync("/api/admin/operational-secrets", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, access.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Admin_can_set_list_and_delete_without_values_being_returned()
    {
        using var factory = new CustomWebApplicationFactory { DevAdmin = true };
        using var client = factory.CreateClient();

        var put = await client.PutAsJsonAsync($"/api/admin/operational-secrets/{OperationalSecretService.TelegramApiId}", new { value = "123456" }, cancellationToken: TestContext.Current.CancellationToken);
        var responseBody = await put.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var list = await client.GetFromJsonAsync<List<OperationalSecretStatus>>("/api/admin/operational-secrets", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain("123456", responseBody);
        Assert.True(list!.Single(item => item.Key == OperationalSecretService.TelegramApiId).Configured);

        using (var scope = factory.Services.CreateScope())
            Assert.Equal("123456", await scope.ServiceProvider.GetRequiredService<ISecretsProvider>()
                .GetSecretAsync(OperationalSecretService.TelegramApiId, TestContext.Current.CancellationToken));

        var delete = await client.DeleteAsync($"/api/admin/operational-secrets/{OperationalSecretService.TelegramApiId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }

    [Fact]
    public async Task Admin_can_configure_the_SoFurry_oauth_app()
    {
        using var factory = new CustomWebApplicationFactory { DevAdmin = true };
        using var client = factory.CreateClient();

        foreach (var key in new[] { OperationalSecretService.SofurryClientId, OperationalSecretService.SofurryClientSecret })
            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync($"/api/admin/operational-secrets/{key}", new { value = "v" }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        var list = await client.GetFromJsonAsync<List<OperationalSecretStatus>>("/api/admin/operational-secrets", cancellationToken: TestContext.Current.CancellationToken);

        var sofurry = list!.Where(item => item.Component == "SoFurry").ToList();
        Assert.Equal(2, sofurry.Count);
        Assert.All(sofurry, item => Assert.True(item.Configured));
    }

    [Fact]
    public async Task Admin_can_configure_the_DeviantArt_oauth_app()
    {
        using var factory = new CustomWebApplicationFactory { DevAdmin = true };
        using var client = factory.CreateClient();

        foreach (var key in new[] { OperationalSecretService.DeviantartClientId, OperationalSecretService.DeviantartClientSecret })
            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync($"/api/admin/operational-secrets/{key}", new { value = "v" }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        var list = await client.GetFromJsonAsync<List<OperationalSecretStatus>>("/api/admin/operational-secrets", cancellationToken: TestContext.Current.CancellationToken);

        var deviantart = list!.Where(item => item.Component == "DeviantArt").ToList();
        Assert.Equal(2, deviantart.Count);
        Assert.All(deviantart, item => Assert.True(item.Configured));
    }

    [Fact]
    public async Task Admin_can_configure_the_LinkedIn_oauth_app()
    {
        using var factory = new CustomWebApplicationFactory { DevAdmin = true };
        using var client = factory.CreateClient();

        foreach (var key in new[] { OperationalSecretService.LinkedinClientId, OperationalSecretService.LinkedinClientSecret })
            Assert.Equal(HttpStatusCode.OK,
                (await client.PutAsJsonAsync($"/api/admin/operational-secrets/{key}", new { value = "v" }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        var list = await client.GetFromJsonAsync<List<OperationalSecretStatus>>("/api/admin/operational-secrets", cancellationToken: TestContext.Current.CancellationToken);

        var linkedin = list!.Where(item => item.Component == "LinkedIn").ToList();
        Assert.Equal(2, linkedin.Count);
        Assert.All(linkedin, item => Assert.True(item.Configured));
    }

    [Fact]
    public async Task Paired_user_agent_settings_require_the_admin_role()
    {
        using var factory = new CustomWebApplicationFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/paired-user-agents", TestContext.Current.CancellationToken)).StatusCode);
        var put = await client.PutAsJsonAsync("/api/admin/paired-user-agents/FurAffinity", new { usePairedUserAgent = false }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);
    }

    [Fact]
    public async Task Admin_can_switch_a_cookie_platform_to_the_default_user_agent()
    {
        using var factory = new CustomWebApplicationFactory { DevAdmin = true };
        using var client = factory.CreateClient();

        var before = await client.GetFromJsonAsync<List<PairedUserAgentSetting>>("/api/admin/paired-user-agents", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(before!, s => s.Platform == "FurAffinity" && s.UsePairedUserAgent);
        Assert.DoesNotContain(before!, s => s.Platform == "BlueSky");

        var put = await client.PutAsJsonAsync("/api/admin/paired-user-agents/FurAffinity", new { usePairedUserAgent = false }, cancellationToken: TestContext.Current.CancellationToken);
        var after = await client.GetFromJsonAsync<List<PairedUserAgentSetting>>("/api/admin/paired-user-agents", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.False(after!.Single(s => s.Platform == "FurAffinity").UsePairedUserAgent);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync("/api/admin/paired-user-agents/BlueSky", new { usePairedUserAgent = false }, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
    }
}
