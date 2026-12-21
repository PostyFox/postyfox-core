using Microsoft.Extensions.DependencyInjection;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Posting;
using PostyFox.Application.Security;
using PostyFox.Application.Services;
using PostyFox.Application.Templating;

namespace PostyFox.Application;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers application services, engines and pipeline handlers.</summary>
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IApiKeyHasher, ApiKeyHasher>();
        services.AddSingleton<ITemplateEngine, TemplateEngine>();
        services.AddSingleton<IConnectorRegistry, ConnectorRegistry>();

        services.AddScoped<ApiKeyService>();
        services.AddScoped<AccountAccessService>();
        services.AddScoped<UserSettingsService>();
        services.AddScoped<TermsOfServiceService>();
        services.AddScoped<ServiceCatalogService>();
        services.AddScoped<TemplateService>();
        services.AddScoped<TagPresetService>();
        services.AddScoped<TextTemplateService>();
        services.AddScoped<SequenceService>();
        services.AddScoped<UserConnectorService>();
        services.AddScoped<ConnectorOperationsService>();
        services.AddScoped<ConnectorDestinationService>();
        services.AddScoped<ConnectorCookiePairingService>();
        services.AddScoped<OperationalSecretService>();
        services.AddScoped<PairedUserAgentService>();
        services.AddScoped<PostIntakeService>();
        services.AddScoped<PostStatusService>();
        services.AddScoped<PostLifecycleService>();
        services.AddScoped<PostDuplicationService>();
        services.AddScoped<PostEditService>();
        services.AddScoped<PostTargetAutomationService>();
        services.AddScoped<PostFollowUpService>();
        services.AddScoped<CommentPollService>();
        services.AddScoped<CommentInboxService>();
        services.AddScoped<MediaCopier>();
        services.AddScoped<PostPayloadCleaner>();
        services.AddScoped<PostRetentionService>();
        services.AddScoped<OrphanStorageService>();
        services.AddScoped<ConnectorTokenRefreshService>();

        services.AddSingleton<Triggers.ITriggerSource, Triggers.GenericHmacTriggerSource>();
        services.AddSingleton<Triggers.ITriggerSourceRegistry, Triggers.TriggerSourceRegistry>();
        services.AddScoped<Triggers.ExternalTriggerService>();

        services.AddScoped<IMessageHandler<GenerateTargetCommand>, GenerateTargetHandler>();
        services.AddScoped<IMessageHandler<DeliverTargetCommand>, DeliverTargetHandler>();
        services.AddScoped<IMessageHandler<ExecuteAutomationCommand>, AutomationExecutionHandler>();
        services.AddScoped<IMessageHandler<PollCommentsCommand>, CommentPollHandler>();

        return services;
    }
}
