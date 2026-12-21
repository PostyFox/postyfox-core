using Microsoft.EntityFrameworkCore;
using PostyFox.Application.Abstractions;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Tests.Support;

/// <summary>EF Core in-memory context implementing IAppDbContext for service unit tests.</summary>
public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options), IAppDbContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<ServiceDefinition> ServiceDefinitions => Set<ServiceDefinition>();
    public DbSet<UserConnector> UserConnectors => Set<UserConnector>();
    public DbSet<ConnectorCookiePairing> ConnectorCookiePairings => Set<ConnectorCookiePairing>();
    public DbSet<ConnectorDestination> ConnectorDestinations => Set<ConnectorDestination>();
    public DbSet<Template> Templates => Set<Template>();
    public DbSet<TagPreset> TagPresets => Set<TagPreset>();
    public DbSet<TextTemplate> TextTemplates => Set<TextTemplate>();
    public DbSet<ExternalTrigger> ExternalTriggers => Set<ExternalTrigger>();
    public DbSet<ExternalInterest> ExternalInterests => Set<ExternalInterest>();
    public DbSet<Post> Posts => Set<Post>();
    public DbSet<PostTarget> PostTargets => Set<PostTarget>();
    public DbSet<PostTargetAutomation> PostTargetAutomations => Set<PostTargetAutomation>();
    public DbSet<PostTargetComment> PostTargetComments => Set<PostTargetComment>();
    public DbSet<CommentView> CommentViews => Set<CommentView>();
    public DbSet<Sequence> Sequences => Set<Sequence>();
    public DbSet<PostFollowUp> PostFollowUps => Set<PostFollowUp>();
    public DbSet<WebhookDedupe> WebhookDedupes => Set<WebhookDedupe>();
    public DbSet<AccountInvite> AccountInvites => Set<AccountInvite>();
    public DbSet<AccountMember> AccountMembers => Set<AccountMember>();
    public DbSet<TermsOfService> TermsOfService => Set<TermsOfService>();
    public DbSet<TermsAcceptance> TermsAcceptances => Set<TermsAcceptance>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ExternalInterest>().HasKey(x => new { x.SourceType, x.ExternalAccount, x.UserId });
        b.Entity<WebhookDedupe>().HasKey(x => new { x.Source, x.MessageId });
        b.Entity<UserConnector>().HasOne(x => x.ServiceDefinition).WithMany().HasForeignKey(x => x.ServiceDefinitionId);
        b.Entity<ConnectorCookiePairing>().HasKey(x => x.TokenHash);
        b.Entity<ConnectorDestination>().HasOne(x => x.Connector).WithMany().HasForeignKey(x => x.ConnectorId);
        b.Entity<PostTargetAutomation>().HasOne(x => x.PostTarget).WithMany(x => x.Automations).HasForeignKey(x => x.PostTargetId);
        b.Entity<PostTargetComment>().HasOne(x => x.PostTarget).WithMany(x => x.Comments).HasForeignKey(x => x.PostTargetId);
        b.Entity<CommentView>().HasKey(x => new { x.UserId, x.ViewerUserId });
        b.Entity<PostFollowUp>().HasOne(x => x.ParentPost).WithMany().HasForeignKey(x => x.ParentPostId);
        b.Entity<AccountMember>().HasKey(x => new { x.OwnerUserId, x.MemberUserId });
        b.Entity<TermsOfService>().HasKey(x => x.Version);
        b.Entity<TermsAcceptance>().HasKey(x => new { x.UserId, x.TermsVersion });
    }

    public static TestDbContext Create()
    {
        var options = new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase($"test-{Guid.NewGuid()}")
            .Options;
        return new TestDbContext(options);
    }
}
