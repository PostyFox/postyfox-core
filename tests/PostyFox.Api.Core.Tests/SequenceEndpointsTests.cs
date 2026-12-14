using System.Net;
using System.Net.Http.Json;
using PostyFox.Api.Core.Tests.Support;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Api.Core.Tests;

public class SequenceEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Sequence_crud_roundtrip()
    {
        var step = new SequenceStep(SequenceStepAction.Post, 2, Bodies: ["Enter: {parent_post_bluesky}"], RepeatHours: 24);
        var created = await (await _client.PutAsJsonAsync("/api/sequences", new SequenceUpsertRequest(null, "Competition", [step]), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<SequenceDto>(cancellationToken: TestContext.Current.CancellationToken);

        var got = await _client.GetFromJsonAsync<SequenceDto>($"/api/sequences/{created!.Id}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Competition", got!.Name);
        Assert.Equal(24, Assert.Single(got.Steps).RepeatHours);

        Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync($"/api/sequences/{created.Id}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/sequences/{created.Id}", TestContext.Current.CancellationToken)).StatusCode);
    }

    public static TheoryData<SequenceUpsertRequest> Invalid => new()
    {
        new SequenceUpsertRequest(null, "No steps", []),
        new SequenceUpsertRequest(null, " ", [new SequenceStep(SequenceStepAction.Repost, 1)]),
        new SequenceUpsertRequest(null, "No body", [new SequenceStep(SequenceStepAction.Post, 1, Bodies: [" "])]),
        new SequenceUpsertRequest(null, "Negative", [new SequenceStep(SequenceStepAction.Repost, -1)]),
        new SequenceUpsertRequest(null, "Too often", [new SequenceStep(SequenceStepAction.Repost, 1, RepeatHours: 0.5)]),
        new SequenceUpsertRequest(null, "No runs", [new SequenceStep(SequenceStepAction.Repost, 1, MaxRuns: 0)])
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Invalid_sequences_are_rejected(SequenceUpsertRequest request) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await _client.PutAsJsonAsync("/api/sequences", request, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
}
