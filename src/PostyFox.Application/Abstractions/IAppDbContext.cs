using Microsoft.EntityFrameworkCore;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Abstractions;

/// <summary>
/// Persistence surface used by the application layer. Implemented by the EF Core
/// <c>AppDbContext</c> in the infrastructure layer.
/// </summary>
public interface IAppDbContext
{
    DbSet<User> Users { get; }
    DbSet<ApiKey> ApiKeys { get; }
    DbSet<ServiceDefinition> ServiceDefinitions { get; }
    DbSet<UserConnector> UserConnectors { get; }
    DbSet<ConnectorCookiePairing> ConnectorCookiePairings { get; }
    DbSet<ConnectorDestination> ConnectorDestinations { get; }
    DbSet<Template> Templates { get; }
    DbSet<TagPreset> TagPresets { get; }
    DbSet<TextTemplate> TextTemplates { get; }
    DbSet<ExternalTrigger> ExternalTriggers { get; }
    DbSet<ExternalInterest> ExternalInterests { get; }
    DbSet<Post> Posts { get; }
    DbSet<PostTarget> PostTargets { get; }
    DbSet<PostTargetAutomation> PostTargetAutomations { get; }
    DbSet<PostTargetComment> PostTargetComments { get; }
    DbSet<CommentView> CommentViews { get; }
    DbSet<Sequence> Sequences { get; }
    DbSet<PostFollowUp> PostFollowUps { get; }
    DbSet<WebhookDedupe> WebhookDedupes { get; }
    DbSet<AccountInvite> AccountInvites { get; }
    DbSet<AccountMember> AccountMembers { get; }
    DbSet<TermsOfService> TermsOfService { get; }
    DbSet<TermsAcceptance> TermsAcceptances { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
