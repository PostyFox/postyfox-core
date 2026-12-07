using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Posting;

/// <summary>Renders a target's content, then enqueues delivery.</summary>
public sealed class GenerateTargetHandler(
    IAppDbContext db,
    ITemplateEngine engine,
    IMessageBus bus,
    IClock clock,
    IConnectorRegistry registry,
    ISecretsProvider secrets,
    ILogger<GenerateTargetHandler> logger) : IMessageHandler<GenerateTargetCommand>
{
    public async Task HandleAsync(GenerateTargetCommand message, CancellationToken ct)
    {
        var target = await db.PostTargets.Include(t => t.Post)
            .FirstOrDefaultAsync(t => t.Id == message.TargetId, ct);
        if (target?.Post is null)
        {
            logger.LogWarning("Generate: target {TargetId} not found", message.TargetId);
            return;
        }
        if (target.Status is TargetStatus.Ready or TargetStatus.Delivering or TargetStatus.Delivered)
            return; // idempotent: already generated
        if (target.Status == TargetStatus.Cancelled)
        {
            logger.LogInformation("Generate: target {TargetId} was cancelled; skipping", message.TargetId);
            return; // user cancelled while this was sitting on the delayed queue
        }

        var post = target.Post;

        var variables = Json.Deserialize<Dictionary<string, string>>(post.VariablesJson) ?? new();
        variables.TryAdd("title", post.Title);
        variables.TryAdd("description", post.Description);

        foreach (var (name, url) in await ResolveParentLinksAsync(post.ParentPostId, target, ct))
            variables[name] = url;

        var tags = Json.Deserialize<List<string>>(post.TagsJson) ?? [];
        var media = Json.Deserialize<List<MediaRef>>(post.MediaManifestJson) ?? [];

        var body = post.Description;
        if (post.TemplateId is { } templateId)
        {
            var template = await db.Templates.FirstOrDefaultAsync(t => t.Id == templateId, ct);
            if (template is not null) body = template.MarkdownBody;
        }

        var supportsTags = true;
        var maxContentLength = (int?)null;
        var splitIntoThread = false;
        if (registry.TryGet(target.Platform, out var connector))
        {
            var descriptor = connector.Describe();
            supportsTags = descriptor.SupportsTags;
            maxContentLength = descriptor.MaxContentLength;
            splitIntoThread = descriptor.SupportsThreads
                && Json.Deserialize<Dictionary<string, string>>(target.OptionsJson)?.GetValueOrDefault(ThreadOption.Field) == ThreadOption.Split;
        }
        if (splitIntoThread && connector is ILimitsConnector limits && target.ConnectorId is { } connectorId)
            maxContentLength = await LiveMaxContentLengthAsync(limits, post.UserId, connectorId, ct) ?? maxContentLength;

        var textTemplateValues = await ResolveTextTemplatesAsync(post.UserId, target.ConnectorId, ct);

        var includeAdvertisingLine = await db.Users
            .Where(u => u.Id == post.UserId)
            .Select(u => u.IncludeAdvertisingLine)
            .FirstOrDefaultAsync(ct);

        var rendered = engine.Render(new RenderRequest(
            target.Platform,
            string.IsNullOrEmpty(post.Title) ? null : post.Title,
            body,
            variables,
            tags,
            media,
            target.Rating,
            target.IncludeTags,
            supportsTags,
            maxContentLength,
            textTemplateValues,
            includeAdvertisingLine,
            splitIntoThread));

        target.RenderedContentJson = Json.Serialize(rendered);
        target.Status = TargetStatus.Ready;
        target.UpdatedAt = clock.UtcNow;
        await UpdateRootStatusAsync(post.Id, ct);
        await db.SaveChangesAsync(ct);

        await bus.PublishAsync(new DeliverTargetCommand { PostId = post.Id, TargetId = target.Id }, ct: ct);
    }

    /// <summary>
    /// The account's live character cap (a Fediverse instance's own limit), so a thread splits at what
    /// the instance accepts rather than the platform's static default. Null when the connector reports
    /// none (fixed-cap platforms) or the lookup fails, leaving the static cap in force.
    /// </summary>
    private async Task<int?> LiveMaxContentLengthAsync(
        ILimitsConnector connector, string userId, Guid connectorId, CancellationToken ct)
    {
        try
        {
            // The instance's public config: no token is used, so none is refreshed here.
            var configJson = await db.UserConnectors.Where(c => c.Id == connectorId)
                .Select(c => c.ConfigJson).FirstOrDefaultAsync(ct) ?? "{}";
            var secretJson = await secrets.GetSecretAsync(UserConnectorService.SecretName(connectorId, userId), ct);
            var context = new ConnectorContext(connectorId, userId, configJson, secretJson, null);
            return (await connector.GetLimitsAsync(context, ct))?.MaxContentLength;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Generate: couldn't read live limits for connector {ConnectorId}; using the static cap", connectorId);
            return null;
        }
    }

    /// <summary>
    /// Resolves every one of the user's text templates (see <c>{{tt:name}}</c>,
    /// <see cref="ITemplateEngine"/>) to a single value for this specific target: its connector's
    /// override when one is set, else the template's default, else an empty string. Resolved fresh at
    /// generate time (not stored on the post), so editing a template after a post is scheduled but
    /// before it fires picks up the newer value.
    /// </summary>
    private async Task<Dictionary<string, string>> ResolveTextTemplatesAsync(
        string userId, Guid? connectorId, CancellationToken ct)
    {
        var templates = await db.TextTemplates.Where(t => t.UserId == userId).ToListAsync(ct);
        var connectorKey = connectorId?.ToString();
        var resolved = new Dictionary<string, string>(templates.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var t in templates)
        {
            var overrides = Json.Deserialize<Dictionary<string, string>>(t.ConnectorValuesJson);
            resolved[t.Name] = connectorKey is not null && overrides is not null
                && overrides.TryGetValue(connectorKey, out var overrideValue)
                ? overrideValue
                : t.DefaultValue;
        }
        return resolved;
    }

    /// <summary>
    /// The parent post's delivered links (issue #36) as <c>parent_post_platform</c>. Where the parent
    /// went to several destinations on one platform, the one this target also posts to wins.
    /// </summary>
    private async Task<Dictionary<string, string>> ResolveParentLinksAsync(Guid? parentPostId, PostTarget target, CancellationToken ct)
    {
        if (parentPostId is null) return new();
        var delivered = await db.PostTargets.AsNoTracking()
            .Where(t => t.PostId == parentPostId && t.Status == TargetStatus.Delivered && t.ExternalUrl != null)
            .ToListAsync(ct);
        return delivered
            .GroupBy(t => $"parent_post_{t.Platform.ToLowerInvariant()}")
            .ToDictionary(g => g.Key, g => g
                .OrderByDescending(t => t.ConnectorId == target.ConnectorId && t.TargetId == target.TargetId)
                .ThenByDescending(t => t.ConnectorId == target.ConnectorId)
                .First().ExternalUrl!);
    }

    private async Task UpdateRootStatusAsync(Guid postId, CancellationToken ct)
    {
        var post = await db.Posts.Include(p => p.Targets).FirstAsync(p => p.Id == postId, ct);
        post.RootStatus = RootStatusCalculator.Compute(post.Targets);
        post.UpdatedAt = clock.UtcNow;
    }
}
