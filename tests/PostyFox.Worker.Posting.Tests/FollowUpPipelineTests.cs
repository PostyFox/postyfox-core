using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostyFox.Application;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Posting;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using PostyFox.Worker.Posting.Tests.Support;
using Xunit;

namespace PostyFox.Worker.Posting.Tests;

/// <summary>End-to-end coverage for follow-ups and sequences (issue #36).</summary>
public class FollowUpPipelineTests
{
    private static async Task<T> With<TService, T>(PipelineHarness h, Func<TService, Task<T>> work) where TService : notnull
    {
        using var scope = h.Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }

    private static CreatePostRequest Request(Guid[] targets, DateTimeOffset? postAt = null, Guid? sequenceId = null) =>
        new(targets, null, "Parent", null, null, null, null, null, postAt, SequenceId: sequenceId);

    private static async Task<Guid> PostAsync(PipelineHarness h, CreatePostRequest request, string user = "u1") =>
        (await With<PostIntakeService, CreatePostResponse?>(h, s => s.CreateAsync(user, request)))!.PostId;

    private static Task<bool> AddAsync(PipelineHarness h, Guid postId, SequenceStep step, string user = "u1") =>
        With<PostFollowUpService, bool>(h, s => s.AddAsync(user, postId, new AddFollowUpsRequest(Step: step)));

    private static async Task SweepAsync(PipelineHarness h)
    {
        foreach (var id in await With<PostFollowUpService, IReadOnlyList<Guid>>(h, s => s.FindDueAsync()))
            await With<PostFollowUpService, bool>(h, async s => { await s.RunAsync(id); return true; });
    }

    private static Task<PostFollowUp> FollowUpAsync(PipelineHarness h) => h.InScopeAsync(db => db.PostFollowUps.SingleAsync());

    private static Task MakeDueAsync(PipelineHarness h) => h.InScopeAsync(db => db.PostFollowUps
        .ExecuteUpdateAsync(s => s.SetProperty(f => f.NextRunAt, DateTimeOffset.UtcNow.AddMinutes(-1))));

    private static async Task<List<string>> ChildBodiesAsync(PipelineHarness h, Guid parentId) =>
        (await h.InScopeAsync(db => db.PostTargets.Where(t => t.Post!.ParentPostId == parentId).ToListAsync()))
        .OrderBy(t => t.CreatedAt)
        .Select(t => Json.Deserialize<RenderedPost>(t.RenderedContentJson!)!.Body)
        .ToList();

    [Fact]
    public async Task Follow_up_posts_to_the_parents_targets_with_its_link_and_finishes()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        Assert.True(await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["See {parent_post_bluesky}|{parent_post_x}"])));

        await SweepAsync(h);
        await SweepAsync(h);

        Assert.Equal(["See http://x|"], await ChildBodiesAsync(h, parent));
        Assert.Equal(FollowUpStatus.Done, (await FollowUpAsync(h)).Status);
    }

    [Fact]
    public async Task Link_prefers_the_same_destination()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("Telegram", succeed: true, supportsMultipleTargets: true));
        var cid = await h.SeedConnectorAsync("u1", "Telegram");
        var a = await h.SeedDestinationAsync(cid, "1", "A");
        var b = await h.SeedDestinationAsync(cid, "2", "B");
        var parent = await PostAsync(h, Request([a, b]));
        await h.InScopeAsync(async db =>
        {
            foreach (var t in await db.PostTargets.ToListAsync()) t.ExternalUrl = $"https://t.me/c/{t.TargetId}/9";
            return await db.SaveChangesAsync();
        });
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["{parent_post_telegram}"]));

        await SweepAsync(h);

        var children = await h.InScopeAsync(db => db.PostTargets.Where(t => t.Post!.ParentPostId == parent).ToListAsync());
        Assert.Equal(2, children.Count);
        Assert.All(children, t => Assert.Equal(
            $"https://t.me/c/{t.TargetId}/9", Json.Deserialize<RenderedPost>(t.RenderedContentJson!)!.Body));
    }

    [Fact]
    public async Task Waits_for_the_parent_to_deliver_then_for_the_delay()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid], DateTimeOffset.UtcNow.AddDays(1)));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 2, Bodies: ["x"]));

        await SweepAsync(h);
        Assert.Null((await FollowUpAsync(h)).NextRunAt);

        await h.InScopeAsync(db => db.Posts.ExecuteUpdateAsync(s => s.SetProperty(p => p.RootStatus, PostRootStatus.Delivered)));
        await SweepAsync(h);

        var updatedAt = await h.InScopeAsync(db => db.Posts.Select(p => p.UpdatedAt).SingleAsync());
        Assert.Equal(updatedAt.AddHours(2), (await FollowUpAsync(h)).NextRunAt);
        Assert.Empty(await ChildBodiesAsync(h, parent));
    }

    [Fact]
    public async Task Is_cancelled_when_the_parent_never_delivers()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid], DateTimeOffset.UtcNow.AddDays(1)));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["x"]));
        await With<PostLifecycleService, CancelOutcome>(h, s => s.CancelAsync("u1", parent));

        await SweepAsync(h);

        Assert.Equal(FollowUpStatus.Cancelled, (await FollowUpAsync(h)).Status);
    }

    [Fact]
    public async Task Repeats_rotating_bodies_until_the_run_limit()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["one", "two"], RepeatHours: 24, MaxRuns: 3));

        await SweepAsync(h);
        Assert.True((await FollowUpAsync(h)).NextRunAt > DateTimeOffset.UtcNow);
        for (var i = 0; i < 4; i++)
        {
            await MakeDueAsync(h);
            await SweepAsync(h);
        }

        Assert.Equal(["one", "two", "one"], await ChildBodiesAsync(h, parent));
        Assert.Equal(FollowUpStatus.Done, (await FollowUpAsync(h)).Status);
    }

    [Fact]
    public async Task Skips_a_run_while_the_previous_post_is_in_flight()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["x"], RepeatHours: 1));
        await SweepAsync(h);
        await h.InScopeAsync(db => db.Posts.Where(p => p.ParentPostId == parent)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.RootStatus, PostRootStatus.Delivering)));

        await MakeDueAsync(h);
        await SweepAsync(h);

        var followUp = await FollowUpAsync(h);
        Assert.Equal(1, followUp.RunCount);
        Assert.True(followUp.NextRunAt > DateTimeOffset.UtcNow);
        Assert.Single(await ChildBodiesAsync(h, parent));
    }

    [Fact]
    public async Task Does_not_run_past_its_end_time()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(
            SequenceStepAction.Post, 0, Bodies: ["x"], RepeatHours: 1, EndAt: DateTimeOffset.UtcNow.AddDays(-1)));

        await SweepAsync(h);

        Assert.Equal(FollowUpStatus.Done, (await FollowUpAsync(h)).Status);
        Assert.Empty(await ChildBodiesAsync(h, parent));
    }

    [Fact]
    public async Task A_failed_run_is_recorded_and_only_stops_a_one_off()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["once"]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["often"], RepeatHours: 1));
        await h.InScopeAsync(db => db.UserConnectors.ExecuteUpdateAsync(s => s.SetProperty(c => c.Enabled, false)));

        await SweepAsync(h);

        var followUps = await h.InScopeAsync(db => db.PostFollowUps.ToListAsync());
        Assert.All(followUps, f => Assert.NotNull(f.Error));
        Assert.Single(followUps, f => f.Status == FollowUpStatus.Failed);
        Assert.Single(followUps, f => f.Status == FollowUpStatus.Active);
    }

    [Fact]
    public async Task Repost_step_reposts_the_parent_each_time_without_piling_up_rules()
    {
        var connector = new ProgrammableConnector("BlueSky", succeed: true, supportsRepost: true);
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Repost, 0, RepeatHours: 24));

        for (var i = 0; i < 2; i++)
        {
            await SweepAsync(h);
            await With<PostTargetAutomationService, int>(h, s => s.EnqueueDueAsync());
            await MakeDueAsync(h);
        }

        Assert.Equal(2, connector.RepostCalls);
        Assert.Equal(1, await h.InScopeAsync(db => db.PostTargetAutomations.CountAsync()));
        var content = await With<PostStatusService, PostContentDto?>(h, s => s.GetContentAsync("u1", parent));
        Assert.Empty(content!.TargetAutomations); // "post again" does not turn it into an author-chosen rule
    }

    [Fact]
    public async Task Stopping_and_adding_are_owner_scoped_and_stopping_ends_it()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        var step = new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["x"]);
        Assert.False(await AddAsync(h, parent, step, "intruder"));
        await AddAsync(h, parent, step);
        var id = (await FollowUpAsync(h)).Id;

        Task<CancelAutomationOutcome> Cancel(string user) =>
            With<PostFollowUpService, CancelAutomationOutcome>(h, s => s.CancelAsync(user, parent, id));
        Assert.Equal(CancelAutomationOutcome.NotFound, await Cancel("intruder"));
        Assert.Equal(CancelAutomationOutcome.Cancelled, await Cancel("u1"));
        Assert.Equal(CancelAutomationOutcome.AlreadyDone, await Cancel("u1"));

        await SweepAsync(h);
        Assert.Empty(await ChildBodiesAsync(h, parent));
    }

    [Fact]
    public async Task Sequence_is_attached_at_intake_and_when_a_draft_is_published()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var sequence = await With<SequenceService, SequenceDto>(h, s => s.UpsertAsync("u1", new SequenceUpsertRequest(
            null, "S", [new SequenceStep(SequenceStepAction.Post, 1, Bodies: ["a"]), new SequenceStep(SequenceStepAction.Repost, 2)])));

        var direct = await PostAsync(h, Request([cid], sequenceId: sequence.Id));
        var draft = await PostAsync(h, Request([cid], sequenceId: sequence.Id) with { IsDraft = true });
        Assert.Equal(sequence.Id, (await With<PostStatusService, PostContentDto?>(h, s => s.GetContentAsync("u1", draft)))!.SequenceId);
        Assert.Equal(2, await h.InScopeAsync(db => db.PostFollowUps.CountAsync()));
        await With<PostIntakeService, PublishDraftResult>(h, s => s.PublishDraftAsync("u1", draft));

        foreach (var id in new[] { direct, draft })
            Assert.Equal(2, (await With<PostStatusService, PostStatusDto?>(h, s => s.GetAsync("u1", id)))!.FollowUps!.Count);
        await h.SeedConnectorAsync("intruder", "BlueSky");
        var other = await h.InScopeAsync(db => db.UserConnectors.Where(c => c.UserId == "intruder").Select(c => c.Id).SingleAsync());
        await Assert.ThrowsAsync<ConnectorValidationException>(() => PostAsync(h, Request([other], sequenceId: sequence.Id), "intruder"));
    }

    [Fact]
    public async Task Clearing_history_keeps_an_active_parent_and_deleting_it_removes_follow_ups()
    {
        using var h = new PipelineHarness(new ProgrammableConnector("BlueSky", succeed: true));
        var cid = await h.SeedConnectorAsync("u1", "BlueSky");
        var parent = await PostAsync(h, Request([cid]));
        await AddAsync(h, parent, new SequenceStep(SequenceStepAction.Post, 0, Bodies: ["x"], RepeatHours: 1));
        await SweepAsync(h);

        Assert.Equal(1, await With<PostLifecycleService, int>(h, s => s.DeleteAllHistoryAsync("u1"))); // the child only
        Assert.True(await With<PostLifecycleService, bool>(h, s => s.DeleteAsync("u1", parent)));

        Assert.Equal(0, await h.InScopeAsync(db => db.PostFollowUps.CountAsync()));
    }
}
