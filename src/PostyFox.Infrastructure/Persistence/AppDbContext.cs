using Microsoft.EntityFrameworkCore;
using PostyFox.Application.Abstractions;
using PostyFox.Domain.Entities;

namespace PostyFox.Infrastructure.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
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
        b.Entity<User>(e => { e.ToTable("users"); e.HasKey(x => x.Id); });

        b.Entity<ApiKey>(e =>
        {
            e.ToTable("api_keys");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Prefix);
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Prefix).HasMaxLength(16);
        });

        b.Entity<ServiceDefinition>(e =>
        {
            e.ToTable("service_definitions");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
        });

        b.Entity<UserConnector>(e =>
        {
            e.ToTable("user_connectors");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
            e.Property(x => x.DefaultRating).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.CredentialSource).HasConversion<string>().HasMaxLength(32);
            e.HasOne(x => x.ServiceDefinition)
                .WithMany()
                .HasForeignKey(x => x.ServiceDefinitionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ConnectorCookiePairing>(e =>
        {
            e.ToTable("connector_cookie_pairings");
            e.HasKey(x => x.TokenHash);
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasIndex(x => x.ConnectorId).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
            e.HasOne(x => x.Connector)
                .WithMany()
                .HasForeignKey(x => x.ConnectorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ConnectorDestination>(e =>
        {
            e.ToTable("connector_destinations");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ConnectorId);
            e.HasIndex(x => new { x.ConnectorId, x.ExternalId }).IsUnique();
            e.HasOne(x => x.Connector)
                .WithMany()
                .HasForeignKey(x => x.ConnectorId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Template>(e =>
        {
            e.ToTable("templates");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
        });

        b.Entity<TagPreset>(e =>
        {
            e.ToTable("tag_presets");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
        });

        // Name uniqueness (case-insensitive, per user) is enforced in TextTemplateService rather than
        // a DB constraint, same approach as the rest of this app's validation.
        b.Entity<TextTemplate>(e =>
        {
            e.ToTable("text_templates");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
        });

        b.Entity<ExternalTrigger>(e =>
        {
            e.ToTable("external_triggers");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SourceType, x.ExternalAccount });
        });

        b.Entity<ExternalInterest>(e =>
        {
            e.ToTable("external_interests");
            e.HasKey(x => new { x.SourceType, x.ExternalAccount, x.UserId });
        });

        b.Entity<Post>(e =>
        {
            e.ToTable("posts");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
            e.Property(x => x.RootStatus).HasConversion<string>().HasMaxLength(32);
            e.HasMany(x => x.Targets).WithOne(x => x.Post!).HasForeignKey(x => x.PostId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Post>().WithMany().HasForeignKey(x => x.ParentPostId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<PostTarget>(e =>
        {
            e.ToTable("post_targets");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.PostId);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Rating).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.OptionsJson).HasDefaultValue("{}");
            e.HasIndex(x => x.CommentsNextPollAt);
            e.Property(x => x.CommentsError).HasMaxLength(1000);
        });

        b.Entity<PostTargetComment>(e =>
        {
            e.ToTable("post_target_comments");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.PostTargetId, x.ExternalId }).IsUnique();
            e.Property(x => x.ExternalId).HasMaxLength(512);
            e.Property(x => x.AuthorName).HasMaxLength(256);
            e.Property(x => x.AuthorUrl).HasMaxLength(2048);
            e.Property(x => x.Url).HasMaxLength(2048);
            e.HasOne(x => x.PostTarget).WithMany(x => x.Comments)
                .HasForeignKey(x => x.PostTargetId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CommentView>(e =>
        {
            e.ToTable("comment_views");
            e.HasKey(x => new { x.UserId, x.ViewerUserId });
        });

        b.Entity<PostTargetAutomation>(e =>
        {
            e.ToTable("post_target_automations");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.PostTargetId);
            e.HasIndex(x => x.DueAt);
            e.Property(x => x.Action).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.HasOne(x => x.PostTarget).WithMany(x => x.Automations)
                .HasForeignKey(x => x.PostTargetId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Sequence>(e =>
        {
            e.ToTable("sequences");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
        });

        b.Entity<PostFollowUp>(e =>
        {
            e.ToTable("post_follow_ups");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Status);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.HasOne(x => x.ParentPost).WithMany()
                .HasForeignKey(x => x.ParentPostId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<WebhookDedupe>(e =>
        {
            e.ToTable("webhook_dedupe");
            e.HasKey(x => new { x.Source, x.MessageId });
        });

        b.Entity<AccountInvite>(e =>
        {
            e.ToTable("account_invites");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.InviteeEmail);
            e.HasIndex(x => x.TokenPrefix);
            e.Property(x => x.TokenPrefix).HasMaxLength(16);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
        });

        b.Entity<AccountMember>(e =>
        {
            e.ToTable("account_members");
            e.HasKey(x => new { x.OwnerUserId, x.MemberUserId });
            e.HasIndex(x => x.MemberUserId);
        });

        b.Entity<TermsOfService>(e =>
        {
            e.ToTable("terms_of_service");
            e.HasKey(x => x.Version);
        });

        b.Entity<TermsAcceptance>(e =>
        {
            e.ToTable("terms_acceptances");
            e.HasKey(x => new { x.UserId, x.TermsVersion });
        });
    }
}
