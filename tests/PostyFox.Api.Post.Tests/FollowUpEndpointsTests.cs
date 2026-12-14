using System.Net;
using System.Net.Http.Json;
using PostyFox.Api.Post.Tests.Support;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Api.Post.Tests;

public class FollowUpEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly AddFollowUpsRequest Request = new(Step: new SequenceStep(SequenceStepAction.Post, 1, Bodies: ["x"]));
    private readonly HttpClient _client = factory.CreateClient();

    private async Task<Guid> CreateAsync(bool isDraft = false) =>
        (await (await _client.PostAsJsonAsync("/api/posts", new { targets = new[] { factory.SeededConnectorId }, title = "t", isDraft }))
            .Content.ReadFromJsonAsync<CreatePostResponse>())!.PostId;

    [Fact]
    public async Task Follow_up_can_be_added_listed_and_stopped()
    {
        var id = await CreateAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PostAsJsonAsync($"/api/posts/{id}/follow-ups", Request, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);

        var followUp = Assert.Single((await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{id}", cancellationToken: TestContext.Current.CancellationToken))!.FollowUps!);
        Assert.Equal(FollowUpStatus.Active, followUp.Status);

        var url = $"/api/posts/{id}/follow-ups/{followUp.Id}";
        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync(url, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.DeleteAsync(url, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Invalid_requests_are_rejected()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync($"/api/posts/{Guid.NewGuid()}/follow-ups", Request, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);

        var draft = await CreateAsync(isDraft: true);
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync($"/api/posts/{draft}/follow-ups", Request, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);

        var id = await CreateAsync();
        foreach (var bad in new[] { new AddFollowUpsRequest(), Request with { SequenceId = Guid.NewGuid() }, new(Guid.NewGuid()) })
            Assert.Equal(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync($"/api/posts/{id}/follow-ups", bad, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
    }
}
