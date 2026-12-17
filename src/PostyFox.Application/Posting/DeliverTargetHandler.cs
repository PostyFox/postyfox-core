using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Options;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Posting;

/// <summary>
/// Delivers a rendered target to its platform connector. On transient failure it retries
/// with exponential backoff (via delayed re-publish) up to the configured attempt limit,
/// then marks the target failed.
/// </summary>
public sealed class DeliverTargetHandler(
    IAppDbContext db,
    IConnectorRegistry registry,
    ISecretsProvider secrets,
    ConnectorTokenRefreshService tokens,
    IMessageBus bus,
    IClock clock,
    IOptions<PipelineOptions> options,
    ILogger<DeliverTargetHandler> logger) : IMessageHandler<DeliverTargetCommand>
{
    private readonly PipelineOptions _options = options.Value;

    public async Task HandleAsync(DeliverTargetCommand message, CancellationToken ct)
    {
        var target = await db.PostTargets.Include(t => t.Post).Include(t => t.Automations)
            .FirstOrDefaultAsync(t => t.Id == message.TargetId, ct);
        if (target?.Post is null)
        {
            logger.LogWarning("Deliver: target {TargetId} not found", message.TargetId);
            return;
        }
        if (target.Status == TargetStatus.Delivered) return; // idempotent
        if (target.Status == TargetStatus.Cancelled)
        {
            logger.LogInformation("Deliver: target {TargetId} was cancelled; skipping", message.TargetId);
            return; // user cancelled while this was sitting on the (retry/delayed) queue
        }
        if (target.RenderedContentJson is null)
        {
            await FailAsync(target, "Target has not been generated", ct);
            return;
        }

        if (!registry.TryGet(target.Platform, out var connector))
        {
            await FailAsync(target, $"No connector registered for platform '{target.Platform}'", ct);
            return;
        }

        var userId = target.Post.UserId;
        string configJson = "{}";
        string? secretJson = null;
        if (target.ConnectorId is { } connectorId)
        {
            var uc = await db.UserConnectors.FirstOrDefaultAsync(c => c.Id == connectorId, ct);
            configJson = uc?.ConfigJson ?? "{}";
            secretJson = await secrets.GetSecretAsync(UserConnectorService.SecretName(connectorId, userId), ct);
            secretJson = await tokens.RefreshIfExpiredAsync(connector, new ConnectorContext(connectorId, userId, configJson, secretJson, null), ct);
            secretJson = await PairedUserAgentService.ApplyAsync(db, target.Platform, secretJson, ct);
        }

        var rendered = Json.Deserialize<RenderedPost>(target.RenderedContentJson)!;
        var context = new ConnectorContext(
            target.ConnectorId ?? Guid.Empty,
            userId,
            EffectiveConfig(connector.Describe().PostOptionsSchema, configJson, target.OptionsJson),
            secretJson,
            target.TargetId);

        target.Status = TargetStatus.Delivering;
        target.Attempts++;
        target.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);

        DeliveryResult result;
        try
        {
            result = await connector.DeliverAsync(context, rendered, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Deliver: connector {Platform} threw for target {TargetId}", target.Platform, target.Id);
            result = DeliveryResult.Fail(ex.Message);
        }

        if (result.Success)
        {
            target.Status = TargetStatus.Delivered;
            target.ExternalId = result.ExternalId;
            target.ExternalUrl = result.ExternalUrl;
            target.Error = null;

            // An automation (issue #323) attaches to a target's delivery moment, not its authoring
            // moment: a scheduled or slow-retrying target's "repost/delete after X hours" only starts
            // counting once it actually goes out. PostAutomationSweeper picks these up once due.
            var deliveredAt = clock.UtcNow;
            foreach (var automation in target.Automations)
                if (automation.Status == AutomationStatus.Pending && automation.DueAt is null)
                    automation.DueAt = deliveredAt.AddHours(automation.DelayHours);

            // Start watching for comments where the platform's can be read (CommentPollSweeper).
            target.DeliveredAt = deliveredAt;
            if (result.ExternalId is not null && connector is ICommentsConnector
                && connector.Describe().CommentWatchHours is { } watchHours)
                target.CommentsNextPollAt = CommentPollSchedule.Next(deliveredAt, deliveredAt, watchHours);
        }
        else if (result.Retryable && target.Attempts < _options.MaxDeliveryAttempts)
        {
            // Back to Ready, not left Delivering: nothing is in flight during the backoff, so the user
            // can still cancel.
            target.Status = TargetStatus.Ready;
            target.Error = result.Error;
            target.UpdatedAt = clock.UtcNow;
            await UpdateRootStatusAsync(target.PostId, ct);
            await db.SaveChangesAsync(ct);

            var backoff = TimeSpan.FromSeconds(_options.RetryBaseSeconds * Math.Pow(2, target.Attempts - 1));
            logger.LogWarning("Deliver: target {TargetId} attempt {Attempt} failed; retrying in {Backoff}s",
                target.Id, target.Attempts, backoff.TotalSeconds);
            await bus.PublishAsync(new DeliverTargetCommand { PostId = target.PostId, TargetId = target.Id }, backoff, ct);
            return;
        }
        else
        {
            MarkFailed(target, result.Error);
        }

        target.UpdatedAt = clock.UtcNow;
        await UpdateRootStatusAsync(target.PostId, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The config a connector actually sees: its stored account config, with every field the platform
    /// declares as a per-submission choice taken from this post's target instead.
    /// <para>
    /// Those fields are stripped from the account config before the target's are applied, so a value
    /// left behind by an older release (when FurAffinity's category/species/gender/folders were
    /// connector settings) cannot silently override what the author chose (or leave a stale default
    /// applying when they chose nothing). Merging into <c>ConfigJson</c> rather than adding a second
    /// channel keeps connectors reading one object.
    /// </para>
    /// </summary>
    private static string EffectiveConfig(string? postOptionsSchema, string configJson, string optionsJson)
    {
        if (postOptionsSchema is null) return configJson;

        var config = ParseObject(configJson);
        var options = ParseObject(optionsJson);
        foreach (var field in ParseObject(postOptionsSchema).Keys)
        {
            if (field.StartsWith('$')) continue; // schema metadata, not a field
            config.Remove(field);
            if (options.TryGetValue(field, out var chosen)) config[field] = chosen;
        }
        return JsonSerializer.Serialize(config, Json.Options);
    }

    private static Dictionary<string, JsonElement> ParseObject(string? json)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in doc.RootElement.EnumerateObject())
                result[property.Name] = property.Value.Clone();
        }
        catch (JsonException) { /* malformed stored JSON: treat as empty rather than failing delivery. */ }
        return result;
    }

    private async Task FailAsync(PostTarget target, string error, CancellationToken ct)
    {
        MarkFailed(target, error);
        target.UpdatedAt = clock.UtcNow;
        await UpdateRootStatusAsync(target.PostId, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// A failed target never delivers, so its pending automations would otherwise sit pending forever
    /// with no DueAt (and show as upcoming on the post list). Same rule as a cancelled target.
    /// </summary>
    private static void MarkFailed(PostTarget target, string? error)
    {
        target.Status = TargetStatus.Failed;
        target.Error = error;
        foreach (var automation in target.Automations.Where(a => a.Status == AutomationStatus.Pending))
            automation.Status = AutomationStatus.Cancelled;
    }

    private async Task UpdateRootStatusAsync(Guid postId, CancellationToken ct)
    {
        var post = await db.Posts.Include(p => p.Targets).FirstAsync(p => p.Id == postId, ct);
        post.RootStatus = RootStatusCalculator.Compute(post.Targets);
        post.UpdatedAt = clock.UtcNow;
    }
}
