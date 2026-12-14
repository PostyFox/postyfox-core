using System.Net;
using System.Net.Http.Json;
using PostyFox.Api.Core.Tests.Support;
using PostyFox.Application.Dtos;
using Xunit;

namespace PostyFox.Api.Core.Tests;

public class TemplateEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Template_crud_roundtrip()
    {
        var created = await (await _client.PutAsJsonAsync("/api/templates", new TemplateUpsertRequest(null, "Daily", "**Live!** {game}"), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<TemplateDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);

        var got = await _client.GetFromJsonAsync<TemplateDto>($"/api/templates/{created!.Id}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Daily", got!.Title);

        var del = await _client.DeleteAsync($"/api/templates/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var missing = await _client.GetAsync($"/api/templates/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }
}
