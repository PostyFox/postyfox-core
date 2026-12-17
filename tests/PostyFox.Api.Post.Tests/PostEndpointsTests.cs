using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostyFox.Api.Post.Tests.Support;
using PostyFox.Application.Dtos;
using PostyFox.Application.Messaging;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using PostyFox.Infrastructure.Persistence;
using Xunit;

namespace PostyFox.Api.Post.Tests;

public class PostEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Create_post_accepts_and_enqueues_then_status_is_queryable()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Hello",
            description = "World",
            tags = new[] { "t" }
        };

        var create = await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);

        Assert.Contains(factory.Bus.Messages, m => m is GenerateTargetCommand);

        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{created!.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(created.PostId, status!.PostId);
        Assert.Equal(PostRootStatus.Queued, status.RootStatus);
        Assert.Single(status.Targets);
        Assert.Equal("DiscordWH", status.Targets[0].Platform);
    }

    [Fact]
    public async Task Create_post_with_no_targets_is_bad_request()
    {
        var create = await _client.PostAsJsonAsync("/api/posts", new { targets = Array.Empty<Guid>(), title = "x" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
    }

    [Fact]
    public async Task Create_draft_is_created_with_no_targets_enqueued()
    {
        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "My draft",
            isDraft = true
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PostRootStatus.Draft, created!.RootStatus);

        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{created.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PostRootStatus.Draft, status!.RootStatus);
        Assert.Empty(status.Targets);
    }

    [Fact]
    public async Task Draft_can_be_saved_with_no_targets_at_all()
    {
        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = Array.Empty<Guid>(),
            title = "Untargeted draft",
            isDraft = true
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
    }

    [Fact]
    public async Task Draft_content_can_be_fetched_updated_and_then_published()
    {
        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = Array.Empty<Guid>(),
            title = "Draft v1",
            description = "first",
            isDraft = true
        }, cancellationToken: TestContext.Current.CancellationToken);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var content = await _client.GetFromJsonAsync<PostContentDto>($"/api/posts/{created!.PostId}/content", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Draft v1", content!.Title);

        var update = await _client.PutAsJsonAsync($"/api/posts/{created.PostId}", new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Draft v2",
            description = "second"
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var updatedContent = await _client.GetFromJsonAsync<PostContentDto>($"/api/posts/{created.PostId}/content", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Draft v2", updatedContent!.Title);
        Assert.Contains(factory.SeededConnectorId, updatedContent.ConnectorIds);

        var publish = await _client.PostAsync($"/api/posts/{created.PostId}/publish", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);
        var published = await publish.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PostRootStatus.Queued, published!.RootStatus);

        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{created.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PostRootStatus.Queued, status!.RootStatus);
        Assert.Single(status.Targets);
        Assert.Contains(factory.Bus.Messages, m => m is GenerateTargetCommand);
    }

    [Fact]
    public async Task Publishing_a_draft_with_no_valid_targets_is_bad_request()
    {
        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = Array.Empty<Guid>(),
            title = "No targets",
            isDraft = true
        }, cancellationToken: TestContext.Current.CancellationToken);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var publish = await _client.PostAsync($"/api/posts/{created!.PostId}/publish", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, publish.StatusCode);
    }

    [Fact]
    public async Task Scheduled_post_can_be_replaced_with_an_edited_version()
    {
        var postAt = DateTimeOffset.UtcNow.AddDays(1);
        var created = await (await _client.PostAsJsonAsync("/api/posts",
            new { targets = new[] { factory.SeededConnectorId }, title = "Before edit", postAt },
            cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var list = await _client.GetFromJsonAsync<List<PostSummaryDto>>("/api/posts", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(list!.Single(p => p.PostId == created!.PostId).CanEdit);
        var before = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{created!.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(before!.CanEdit);

        var replace = await _client.PostAsJsonAsync($"/api/posts/{created!.PostId}/replace",
            new { targets = new[] { factory.SeededConnectorId }, title = "After edit", postAt },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, replace.StatusCode);
        var replaced = await replace.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var original = await _client.GetAsync($"/api/posts/{created.PostId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, original.StatusCode);
        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{replaced!.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("After edit", status!.Title);
    }

    [Fact]
    public async Task Replacing_a_draft_conflicts()
    {
        var draft = await (await _client.PostAsJsonAsync("/api/posts",
            new { targets = new[] { factory.SeededConnectorId }, title = "Draft", isDraft = true },
            cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var replace = await _client.PostAsJsonAsync($"/api/posts/{draft!.PostId}/replace",
            new { targets = new[] { factory.SeededConnectorId }, title = "x" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, replace.StatusCode);
    }

    [Fact]
    public async Task Updating_or_publishing_an_already_published_post_conflicts()
    {
        var body = new { targets = new[] { factory.SeededConnectorId }, title = "Already sent" };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var update = await _client.PutAsJsonAsync($"/api/posts/{created!.PostId}", body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);

        var publish = await _client.PostAsync($"/api/posts/{created.PostId}/publish", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, publish.StatusCode);
    }

    [Fact]
    public async Task Updating_or_publishing_an_unknown_post_is_not_found()
    {
        var id = Guid.NewGuid();
        var update = await _client.PutAsJsonAsync($"/api/posts/{id}", new { targets = Array.Empty<Guid>(), title = "x" }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);

        var publish = await _client.PostAsync($"/api/posts/{id}/publish", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, publish.StatusCode);
    }

    [Fact]
    public async Task Unknown_post_status_is_not_found()
    {
        var resp = await _client.GetAsync($"/api/posts/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Cancel_moves_queued_post_to_cancelled_then_second_cancel_conflicts()
    {
        var body = new { targets = new[] { factory.SeededConnectorId }, title = "ToCancel", description = "x" };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var cancel = await _client.PostAsync($"/api/posts/{created!.PostId}/cancel", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);

        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{created.PostId}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(PostRootStatus.Cancelled, status!.RootStatus);
        Assert.All(status.Targets, t => Assert.Equal(TargetStatus.Cancelled, t.Status));

        // Nothing left to cancel now.
        var again = await _client.PostAsync($"/api/posts/{created.PostId}/cancel", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Cancel_unknown_post_is_not_found()
    {
        var resp = await _client.PostAsync($"/api/posts/{Guid.NewGuid()}/cancel", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Delete_removes_post_then_status_is_not_found()
    {
        var body = new { targets = new[] { factory.SeededConnectorId }, title = "ToDelete", description = "x" };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var del = await _client.DeleteAsync($"/api/posts/{created!.PostId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);

        var status = await _client.GetAsync($"/api/posts/{created.PostId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);

        var delAgain = await _client.DeleteAsync($"/api/posts/{created.PostId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, delAgain.StatusCode);
    }

    [Fact]
    public async Task Duplicate_returns_authored_fields_for_recreate()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Reusable",
            description = "Body text",
            tags = new[] { "a", "b" }
        };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var dup = await _client.PostAsync($"/api/posts/{created!.PostId}/duplicate", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, dup.StatusCode);
        var content = await dup.Content.ReadFromJsonAsync<PostContentDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Reusable", content!.Title);
        Assert.Equal("Body text", content.Description);
        Assert.Equal(["a", "b"], content.Tags);
        Assert.Contains(factory.SeededConnectorId, content.ConnectorIds);
    }

    [Fact]
    public async Task Duplicate_unknown_post_is_not_found()
    {
        var resp = await _client.PostAsync($"/api/posts/{Guid.NewGuid()}/duplicate", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task List_returns_created_post_and_active_filter_reflects_status()
    {
        var body = new { targets = new[] { factory.SeededConnectorId }, title = "Listed", description = "x" };
        var create = await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var all = await _client.GetFromJsonAsync<List<PostSummaryDto>>("/api/posts", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(all!, p => p.PostId == created!.PostId && p.Title == "Listed");

        // A freshly-created post is Queued (active), so it appears under filter=active too.
        var active = await _client.GetFromJsonAsync<List<PostSummaryDto>>("/api/posts?filter=active", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(active!, p => p.PostId == created!.PostId);
    }

    /// <summary>
    /// `targetOptions` is a Guid-keyed dictionary, so it is worth proving over real HTTP rather than
    /// only against the service: create with per-submission choices, then read them back off the
    /// duplicate endpoint that re-seeds the compose form.
    /// </summary>
    [Fact]
    public async Task Per_submission_platform_options_round_trip_through_the_api()
    {
        var connectorId = SeedFurAffinityConnector();

        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = new[] { connectorId },
            title = "Filed",
            description = "x",
            tags = new[] { "t" },
            targetOptions = new Dictionary<string, Dictionary<string, string>>
            {
                [connectorId.ToString()] = new() { ["Category"] = "13", ["Species"] = "6016" }
            }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var duplicate = await _client.PostAsync($"/api/posts/{created!.PostId}/duplicate", null, TestContext.Current.CancellationToken);
        var content = await duplicate.Content.ReadFromJsonAsync<PostContentDto>(cancellationToken: TestContext.Current.CancellationToken);
        var options = Assert.Single(content!.TargetOptions);
        Assert.Equal(connectorId, options.Key);
        Assert.Equal("13", options.Value["Category"]);
        Assert.Equal("6016", options.Value["Species"]);
    }

    [Fact]
    public async Task An_option_outside_the_platforms_choices_is_rejected()
    {
        var connectorId = SeedFurAffinityConnector();

        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = new[] { connectorId },
            title = "Filed",
            tags = new[] { "t" },
            targetOptions = new Dictionary<string, Dictionary<string, string>>
            {
                [connectorId.ToString()] = new() { ["Category"] = "not-a-category" }
            }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        var problem = await create.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: TestContext.Current.CancellationToken);
        var error = problem.GetProperty("error").GetString()!;
        Assert.Contains("My FA", error);   // names the target, since a post can have several
        Assert.Contains("Category", error);
    }

    /// <summary>
    /// JSON dictionary keys are untouched by naming policies, so a client serialising with camelCase
    /// web defaults sends `category` for a declared `Category`. That must land on the field rather
    /// than being dropped: a dropped choice silently becomes the platform's default.
    /// </summary>
    [Fact]
    public async Task Option_field_names_are_matched_regardless_of_casing()
    {
        var connectorId = SeedFurAffinityConnector();

        var create = await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = new[] { connectorId },
            title = "Filed",
            tags = new[] { "t" },
            targetOptions = new Dictionary<string, Dictionary<string, string>>
            {
                [connectorId.ToString()] = new() { ["category"] = "13", ["unknownField"] = "ignored" }
            }
        }, cancellationToken: TestContext.Current.CancellationToken);
        var created = await create.Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var duplicate = await _client.PostAsync($"/api/posts/{created!.PostId}/duplicate", null, TestContext.Current.CancellationToken);
        var content = await duplicate.Content.ReadFromJsonAsync<PostContentDto>(cancellationToken: TestContext.Current.CancellationToken);
        var options = Assert.Single(content!.TargetOptions).Value;
        Assert.Equal("13", options["Category"]);          // stored under the schema's own spelling
        Assert.DoesNotContain("unknownField", options.Keys); // undeclared keys never reach a connector
    }

    [Fact]
    public async Task DeleteHistory_removes_terminal_posts_and_keeps_active_and_drafts()
    {
        var body = new { targets = new[] { factory.SeededConnectorId }, title = "History target", description = "x" };
        var terminal = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        var active = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        var draft = await (await _client.PostAsJsonAsync("/api/posts", new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Draft",
            isDraft = true
        }, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var post = await db.Posts.SingleAsync(p => p.Id == terminal!.PostId, cancellationToken: TestContext.Current.CancellationToken);
            post.RootStatus = PostRootStatus.Delivered;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        // The shared fixture's DB may carry terminal posts left behind by other tests in this class
        // (e.g. a cancelled post), so assert on this test's own posts rather than an exact total count.
        var delete = await _client.DeleteAsync("/api/posts/history", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var result = await delete.Content.ReadFromJsonAsync<DeleteHistoryResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result!.DeletedCount >= 1);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/posts/{terminal!.PostId}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/posts/{active!.PostId}", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/posts/{draft!.PostId}", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task DeleteHistory_second_call_in_a_row_finds_nothing_left_to_delete()
    {
        await _client.DeleteAsync("/api/posts/history", TestContext.Current.CancellationToken); // clear whatever earlier tests in this class left behind
        var delete = await _client.DeleteAsync("/api/posts/history", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        var result = await delete.Content.ReadFromJsonAsync<DeleteHistoryResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, result!.DeletedCount);
    }

    [Fact]
    public async Task Create_with_an_automation_rule_then_status_shows_it_pending()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Automated",
            description = "x",
            targetAutomations = new Dictionary<string, object[]>
            {
                [factory.SeededConnectorId.ToString()] = [new { action = (int)AutomationAction.Delete, delayHours = 6 }]
            }
        };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);

        var status = await (await _client.GetAsync($"/api/posts/{created!.PostId}", TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<PostStatusDto>(cancellationToken: TestContext.Current.CancellationToken);

        var target = Assert.Single(status!.Targets);
        var automation = Assert.Single(target.Automations!);
        Assert.Equal(AutomationAction.Delete, automation.Action);
        Assert.Equal(6, automation.DelayHours);
        Assert.Equal(AutomationStatus.Pending, automation.Status);
        Assert.Null(automation.DueAt); // not delivered yet in this test
    }

    [Fact]
    public async Task Create_with_an_automation_rule_the_platform_does_not_support_is_rejected()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Bad automation",
            description = "x",
            targetAutomations = new Dictionary<string, object[]>
            {
                [factory.SeededConnectorId.ToString()] = [new { action = (int)AutomationAction.Repost, delayHours = 6 }]
            }
        };
        var response = await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CancelAutomation_marks_a_pending_rule_cancelled()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Cancel me",
            description = "x",
            targetAutomations = new Dictionary<string, object[]>
            {
                [factory.SeededConnectorId.ToString()] = [new { action = (int)AutomationAction.Delete, delayHours = 6 }]
            }
        };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        var status = await (await _client.GetAsync($"/api/posts/{created!.PostId}", TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<PostStatusDto>(cancellationToken: TestContext.Current.CancellationToken);
        var automationId = status!.Targets.Single().Automations!.Single().Id;

        var cancel = await _client.DeleteAsync($"/api/posts/{created.PostId}/automations/{automationId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);

        var reloaded = await (await _client.GetAsync($"/api/posts/{created.PostId}", TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<PostStatusDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(AutomationStatus.Cancelled, reloaded!.Targets.Single().Automations!.Single().Status);
    }

    [Fact]
    public async Task CancelAutomation_a_second_time_conflicts()
    {
        var body = new
        {
            targets = new[] { factory.SeededConnectorId },
            title = "Cancel twice",
            description = "x",
            targetAutomations = new Dictionary<string, object[]>
            {
                [factory.SeededConnectorId.ToString()] = [new { action = (int)AutomationAction.Delete, delayHours = 6 }]
            }
        };
        var created = await (await _client.PostAsJsonAsync("/api/posts", body, cancellationToken: TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<CreatePostResponse>(cancellationToken: TestContext.Current.CancellationToken);
        var status = await (await _client.GetAsync($"/api/posts/{created!.PostId}", TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<PostStatusDto>(cancellationToken: TestContext.Current.CancellationToken);
        var automationId = status!.Targets.Single().Automations!.Single().Id;
        await _client.DeleteAsync($"/api/posts/{created.PostId}/automations/{automationId}", TestContext.Current.CancellationToken);

        var second = await _client.DeleteAsync($"/api/posts/{created.PostId}/automations/{automationId}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task CancelAutomation_unknown_id_is_not_found()
    {
        var response = await _client.DeleteAsync($"/api/posts/{Guid.NewGuid()}/automations/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// FurAffinity is the platform that declares per-submission options; the fixture only seeds
    /// Discord, so add one per test (a fresh id keeps the shared fixture's rows independent).
    /// </summary>
    private Guid SeedFurAffinityConnector()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!db.ServiceDefinitions.Any(s => s.Id == "FurAffinity"))
            db.ServiceDefinitions.Add(new ServiceDefinition
            {
                Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true,
                ConfigSchema = "{}"
            });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = id, UserId = "dev-user", ServiceDefinitionId = "FurAffinity",
            DisplayName = "My FA", ConfigJson = "{}", Enabled = true
        });
        db.SaveChanges();
        return id;
    }

    [Fact]
    public async Task Title_of_a_finished_post_can_be_changed_but_not_a_draft_or_queued_one()
    {
        async Task<Guid> Create(bool isDraft) => (await (await _client.PostAsJsonAsync("/api/posts",
            new { targets = new[] { factory.SeededConnectorId }, title = "Old", isDraft }))
            .Content.ReadFromJsonAsync<CreatePostResponse>())!.PostId;
        var draft = await Create(isDraft: true);
        var queued = await Create(isDraft: false);
        var delivered = await Create(isDraft: false);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Posts.SingleAsync(p => p.Id == delivered, cancellationToken: TestContext.Current.CancellationToken)).RootStatus = PostRootStatus.Delivered;
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var body = new RenamePostRequest("What it was about");
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutAsJsonAsync($"/api/posts/{delivered}/title", body, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PutAsJsonAsync($"/api/posts/{draft}/title", body, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PutAsJsonAsync($"/api/posts/{queued}/title", body, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.PutAsJsonAsync($"/api/posts/{Guid.NewGuid()}/title", body, cancellationToken: TestContext.Current.CancellationToken)).StatusCode);

        var status = await _client.GetFromJsonAsync<PostStatusDto>($"/api/posts/{delivered}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("What it was about", status!.Title);
    }
}
