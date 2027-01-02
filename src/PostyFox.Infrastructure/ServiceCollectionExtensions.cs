using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Neillans.Adapters.Secrets.AzureKeyVault;
using Neillans.Adapters.Secrets.BitWarden;
using Neillans.Adapters.Secrets.Core;
using Neillans.Adapters.Secrets.HashiCorpVault;
using Neillans.Adapters.Secrets.Infisical;
using Neillans.Adapters.Secrets.InMemory;
using OpenTelemetry.Trace;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Infrastructure.Avatars;
using PostyFox.Infrastructure.Connectors;
using PostyFox.Infrastructure.Email;
using PostyFox.Infrastructure.Http;
using PostyFox.Infrastructure.Media;
using PostyFox.Infrastructure.Messaging;
using PostyFox.Infrastructure.Persistence;
using PostyFox.Infrastructure.Storage;
using PostyFox.Infrastructure.Telemetry;

namespace PostyFox.Infrastructure;

public static class ServiceCollectionExtensions
{
    // Same field-descriptor format as ServiceDefinition.ConfigSchema (see ServiceDefinitionSeeder).
    // A blank/omitted value means "no content warning": the connector never falls back to the post
    // title or anything else authored elsewhere.
    private const string FediversePostOptionsSchema = $$"""
        { "ContentWarning": {
            "label": "Content warning",
            "placeholder": "Leave blank to post without one",
            "help": "Hides the post body behind a click-to-reveal warning showing this text. Independent of the post title.",
            "maxLength": 500
          },
          {{ThreadOption.SchemaField}} }
        """;

    private const string XPostOptionsSchema = $$"""
        { {{ThreadOption.SchemaField}} }
        """;

    // Per-post Bluesky choices. Languages also exists on the connector config as the default; post
    // options are applied over config at delivery, so a value here wins (see DeliverTargetHandler).
    private const string BlueskyPostOptionsSchema = $$"""
        { "Languages": {
            "label": "Languages",
            "placeholder": "Connector default",
            "help": "Up to three language codes, e.g. en or pt-BR. Bluesky uses them for feeds and translation.",
            "pattern": "^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*( *, *[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*){0,2}$",
            "message": "Enter up to three language codes separated by commas, e.g. en, pt-BR."
          },
          "Replies": {
            "label": "Who can reply",
            "placeholder": "Everyone (default)",
            "options": [
              {"value":"nobody","label":"Nobody"},
              {"value":"mentioned","label":"Mentioned users"},
              {"value":"following","label":"People you follow"},
              {"value":"followers","label":"Your followers"},
              {"value":"mentioned,following","label":"Mentioned users and people you follow"}
            ]
          },
          "Quotes": {
            "label": "Quote posts",
            "placeholder": "Allowed (default)",
            "options": [
              {"value":"disabled","label":"Disabled"}
            ]
          },
          {{ThreadOption.SchemaField}} }
        """;

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<S3Options>(config.GetSection(S3Options.SectionName));
        services.Configure<RabbitMqOptions>(config.GetSection(RabbitMqOptions.SectionName));
        services.Configure<PipelineOptions>(config.GetSection(PipelineOptions.SectionName));
        services.Configure<RetentionOptions>(config.GetSection(RetentionOptions.SectionName));
        services.Configure<ConnectorRefreshOptions>(config.GetSection(ConnectorRefreshOptions.SectionName));
        services.Configure<MediaOptions>(config.GetSection(MediaOptions.SectionName));
        services.Configure<EmailOptions>(config.GetSection(EmailOptions.SectionName));
        services.AddSingleton<IEmailSender, SmtpEmailSender>();

        // Profile images (issue #420): proxied from Gravatar so the browser never contacts it.
        services.AddMemoryCache();
        services.AddHttpClient(nameof(GravatarAvatarProvider), c =>
        {
            c.Timeout = TimeSpan.FromSeconds(5);
            OutboundHttp.UseDefaultUserAgent(c);
        });
        services.AddSingleton<IAvatarProvider, GravatarAvatarProvider>();

        var conn = config.GetConnectionString("Postgres")
                   ?? "Host=localhost;Port=5432;Database=postyfox;Username=postyfox;Password=postyfox";
        services.AddDbContext<AppDbContext>(o =>
            o.UseNpgsql(conn, npg => npg.MigrationsAssembly(typeof(AppDbContext).Assembly.FullName)));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        services.AddSingleton<IObjectStore, S3ObjectStore>();
        AddSecretsProvider(services, config);

        services.AddSingleton<RabbitMqConnection>();
        services.AddSingleton<IMessageBus, RabbitMqMessageBus>();

        // --- Media normalisation (core, shared by every in-process connector) ---
        // Images/video are resized/transcoded to each platform's limits before upload, so nothing is
        // ever sent at the wrong size/format. Node-delivered platforms normalise in connectors-node.
        services.AddSingleton<ImageSharpImageProcessor>();
        services.AddSingleton<IImageMeasurer, ImageSharpImageMeasurer>();
        services.AddSingleton<FfmpegVideoProcessor>();
        services.AddSingleton<IMediaProcessor, MediaProcessor>();
        services.AddSingleton<IMediaResolver, MediaResolver>();

        // --- Connectors ---
        // Discord webhook (in-process HTTP)
        services.Configure<DiscordOptions>(config.GetSection(DiscordOptions.SectionName));
        services.AddHttpClient(nameof(DiscordWebhookConnector), OutboundHttp.UseDefaultUserAgent)
            .RemoveAllLoggers(); // they log the full URL, and a webhook's URL holds its token
        // Registered ahead of the hosts' exporters, so spans are trimmed before they are sent.
        services.ConfigureOpenTelemetryTracerProvider(t => t.AddProcessor(new WebhookUrlTrimmer()));
        services.AddSingleton<IConnector, DiscordWebhookConnector>();

        // Telegram: MTProto user account via WTelegramClient (behind a gateway seam)
        services.AddSingleton<ITelegramGateway, WTelegramGateway>();
        services.AddSingleton<IConnector, TelegramConnector>();

        // Bluesky + Tumblr: delegated to the Node connectors service over HTTP
        services.Configure<NodeConnectorsOptions>(config.GetSection(NodeConnectorsOptions.SectionName));
        // HttpConnector applies its own per-operation limits (NodeConnectorsOptions).
        services.AddHttpClient(nameof(HttpConnector), c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "BlueSky",
            new ConnectorDescriptor(
                "BlueSky",
                "Bluesky",
                SupportsTitle: false,
                SupportsMedia: true,
                SupportsThreads: true,
                MaxContentLength: 300,
                SupportsRating: true,
                SupportsTags: false,
                // atproto OAuth (confidential client); app passwords still work as a fallback.
                SupportsOAuth: true,
                // Bluesky's atproto agent supports both natively: see HttpConnector's IRepostConnector/
                // IDeleteConnector implementation and bluesky.ts in connectors-node.
                SupportsRepost: true,
                SupportsDelete: true,
                PostOptionsSchema: BlueskyPostOptionsSchema,
                RepostNetwork: "atproto",
                // Replies read with getPostThread (needs the rpc scope bluesky-oauth.ts asks for).
                CommentWatchHours: 168),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Tumblr",
            new ConnectorDescriptor("Tumblr", "Tumblr", SupportsTitle: true, SupportsMedia: true, SupportsThreads: false, MaxContentLength: null, SupportsOAuth: true, SupportsTags: true,
                // Tumblr has no native "reblog your own post" concept worth automating; deleting a
                // post is a normal API call (tumblr.js deletePost).
                SupportsDelete: true,
                // Replies come from the notes endpoint, whose app-wide cap (5,000 calls a day per
                // consumer key) every user shares, so Tumblr posts are watched for a day only.
                CommentWatchHours: 24),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "FurAffinity",
            new ConnectorDescriptor(
                "FurAffinity",
                "FurAffinity",
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                MaxContentLength: null,
                // FurAffinity has no API: delivery reuses the user's browser session, handed over by
                // the PostyFox Connect extension. `a`/`b` are its session cookie pair, always present
                // once logged in. `cf_clearance` is Cloudflare's own challenge-passed cookie, bound to
                // the browser that solved it (UA and IP): optional because it only exists after a
                // recent challenge, so requiring it would break pairing for anyone who hasn't hit one
                // lately. Carrying it over when present (alongside the paired UA, see
                // ConnectorCookiePairingService) avoids a guaranteed re-challenge on the very first
                // server-side request, though a differing egress IP can still invalidate it regardless.
                CookiePairing: new CookiePairingSpec(
                    SiteUrl: "https://www.furaffinity.net/",
                    LoginUrl: "https://www.furaffinity.net/login",
                    CookieNames: ["a", "b"],
                    OptionalCookieNames: ["cf_clearance"]),
                SupportsRating: true,
                RequiresRating: true,
                SupportsTags: true,
                RequiresTags: true,
                // Category/theme/species/gender/folders are chosen per submission on FurAffinity's own
                // form, so they belong to the post rather than the account. The lists run to ~500
                // entries, see Persistence/Schemas/README.md for provenance and regeneration.
                PostOptionsSchema: EmbeddedSchema.Load("furaffinity-post-options.schema.json"),
                // A post with no media becomes a journal, which takes no tags or rating.
                SupportsTextOnly: true,
                Warning: new ConnectorWarning(
                    "FurAffinity has no API, so PostyFox posts through your logged-in browser session. "
                    + "Its terms of service prohibit automated access that negatively impacts site performance "
                    + "(section 3.9.4), and the account is yours to answer for.",
                    "https://www.furaffinity.net/tos",
                    "FurAffinity Terms of Service")
                // No SupportsRepost/SupportsDelete: FurAffinity has no API, so both would mean scripting
                // another multi-step, CSRF-guarded browser-session form flow. Deliberately left out of
                // this pass rather than shipped untested against the real site.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));
        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Toyhouse",
            new ConnectorDescriptor(
                "Toyhouse",
                "Toyhouse",
                // Images are attached to character pages rather than posted with their own title, and
                // the site has no tags field either (see PostOptionsSchema for the actual per-upload
                // choices: caption maps from the post body, character IDs, artist credit, privacy).
                SupportsTitle: false,
                SupportsMedia: true,
                SupportsThreads: false,
                MaxContentLength: 255,
                // Toyhouse has no API either: same browser-session handoff as FurAffinity, fronted by
                // Cloudflare just as aggressively (even the anonymous homepage returns a JS challenge).
                // The required cookie is Laravel's own "remember me" cookie, not `laravel_session`:
                // that session cookie is short-lived (Laravel's default is 120 minutes of inactivity)
                // and gets purged from the jar once expired, so most of the time a browser that's
                // "logged in" from the user's perspective (auto re-authenticated via remember-me on
                // its next visit) simply won't have one to hand over. `remember_web_<hash>` is
                // long-lived (years) and alone is enough for Laravel's SessionGuard to re-authenticate
                // a request and mint a fresh session — the hash is `sha1('Illuminate\Auth\SessionGuard')`,
                // a fixed constant for any default-configuration Laravel app's "web" guard, not a
                // per-site or per-user secret. `laravel_session`/`cf_clearance` are collected as
                // optional extras when present, never required.
                CookiePairing: new CookiePairingSpec(
                    SiteUrl: "https://toyhou.se/",
                    LoginUrl: "https://toyhou.se/~account/login",
                    CookieNames: ["remember_web_59ba36addc2b2f9401580f014c7f58ea4e30989d"],
                    OptionalCookieNames: ["laravel_session", "cf_clearance"]),
                SupportsRating: true,
                RequiresRating: true,
                SupportsTags: false,
                RequiresTags: false,
                // An upload is an image on a character page; the connector rejects a post with none.
                RequiresMedia: true,
                // Character IDs, artist credit, and privacy/watermark choices are chosen per upload on
                // Toyhouse's own form, so they belong to the post rather than the account, the same
                // reasoning as FurAffinity's category/species/gender/folders.
                PostOptionsSchema: EmbeddedSchema.Load("toyhouse-post-options.schema.json"),
                Warning: new ConnectorWarning(
                    "Toyhouse has no API, so PostyFox posts through your logged-in browser session. "
                    + "That is not an officially supported method, and the site may restrict the account.",
                    "https://toyhou.se/~tos",
                    "Toyhouse Terms of Service")
                // No SupportsRepost/SupportsDelete: Toyhouse has no API, so both would mean scripting
                // another multi-step, CSRF-guarded browser-session form flow. Deliberately left out of
                // this pass rather than shipped untested against the real site.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "X",
            new ConnectorDescriptor(
                "X",
                "X",
                SupportsTitle: false,
                SupportsMedia: true,
                SupportsThreads: true,
                // Hashtags are woven into the body by the template engine, as for Bluesky.
                SupportsTags: false,
                // The 280-character limit of a standard account; longer posts need X Premium, which
                // the connector does not attempt.
                MaxContentLength: 280,
                // X's official API is paid, so delivery reuses the user's browser session through the
                // rettiwt-api library, handed over by the PostyFox Connect extension. The library's
                // "API key" is just these three cookies: the session token, the CSRF token and the
                // account id. This breaks X's terms of service on automated access and can get the
                // account suspended; the Warning below is shown before the user connects.
                CookiePairing: new CookiePairingSpec(
                    SiteUrl: "https://x.com/",
                    LoginUrl: "https://x.com/i/flow/login",
                    CookieNames: ["auth_token", "ct0", "twid"],
                    OptionalCookieNames: []),
                Warning: new ConnectorWarning(
                    "X has no free posting API, so PostyFox posts through your logged-in browser session "
                    + "using the open-source Rettiwt-API library. This goes against X's terms of service on "
                    + "automated access, and X may suspend or ban the account. Connect only an account you "
                    + "can afford to lose.",
                    "https://github.com/Rishikant181/Rettiwt-API#readme",
                    "Rettiwt-API documentation and warning"),
                // No SupportsRepost/SupportsDelete: not wired up in this pass.
                PostOptionsSchema: XPostOptionsSchema),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Kofi",
            new ConnectorDescriptor(
                "Kofi",
                "Ko-fi",
                // Ko-fi has no posting API: same browser-session handoff as FurAffinity/Toyhouse. Posts
                // without media become articles, posts with images become gallery items. Both need a
                // title. The audience is chosen per post (see PostOptionsSchema).
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                MaxContentLength: null,
                // kofi_identity_cookie is the login cookie. kofiweb.session, the ASP.NET antiforgery
                // cookie and Cloudflare's cf_clearance are collected when present, never required: the
                // antiforgery cookie is also re-issued by the site on the first request.
                CookiePairing: new CookiePairingSpec(
                    SiteUrl: "https://ko-fi.com/",
                    LoginUrl: "https://ko-fi.com/account/login",
                    CookieNames: ["kofi_identity_cookie"],
                    OptionalCookieNames: ["kofiweb.session", ".AspNetCore.Antiforgery.vfD8k5plZXs", "cf_clearance"]),
                PostOptionsSchema: EmbeddedSchema.Load("kofi-post-options.schema.json")
                // No SupportsRepost/SupportsDelete: no API, and untested against the real site.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Artconomy",
            new ConnectorDescriptor(
                "Artconomy",
                "Artconomy",
                // Artconomy's own frontend is a client of its JSON API, which the connector calls with
                // the user's browser session. A post with an image becomes a gallery submission (one
                // file each), a post without one becomes a journal.
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                // A submission caption is capped at 2000 characters; journals allow 5000.
                MaxContentLength: 2000,
                // Django's session cookie, plus its CSRF cookie: the API's session authentication
                // rejects any write without a matching X-CSRFToken header. Both exist whenever the user
                // is logged in. Sessions last a year.
                CookiePairing: new CookiePairingSpec(
                    SiteUrl: "https://artconomy.com/",
                    LoginUrl: "https://artconomy.com/auth/login/",
                    CookieNames: ["sessionid", "csrftoken"],
                    OptionalCookieNames: ["cf_clearance"]),
                // Artconomy's General/Mature/Adult/Extreme ratings map one-to-one onto ContentRating.
                SupportsRating: true,
                RequiresRating: true,
                SupportsTags: true,
                // The API rejects a submission with fewer than five tags.
                RequiresTags: true,
                MinTags: 5,
                // Journals take no tags or rating.
                SupportsTextOnly: true,
                PostOptionsSchema: EmbeddedSchema.Load("artconomy-post-options.schema.json"),
                Warning: new ConnectorWarning(
                    "Artconomy has no public posting API, so PostyFox posts through your logged-in browser "
                    + "session using the same requests the site itself makes. That is not an officially "
                    + "supported method, and the account is yours to answer for.",
                    "https://artconomy.com/legal-and-policies/terms-of-service/",
                    "Artconomy Terms of Service")
                // No SupportsRepost/SupportsDelete: not wired up in this pass.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        // Fediverse platforms: all delivered by the megalodon connector in the Node service, all via
        // an instance-scoped OAuth/MiAuth connect flow. They differ only in display name and the
        // default max content length (a UI hint; instances configure their own limit). MaxContentLength
        // null means "no client-side cap".
        void AddFediverse(string platform, string displayName, int? maxContentLength) =>
            services.AddSingleton<IConnector>(sp => new HttpConnector(
                platform,
                new ConnectorDescriptor(
                    platform, displayName, SupportsTitle: false, SupportsMedia: true, SupportsThreads: true,
                    MaxContentLength: maxContentLength, SupportsOAuth: true, SupportsTags: false,
                    // The content warning is authored per submission (like FurAffinity's category etc.)
                    // rather than assumed from the post title, see megalodon.ts's use of this field.
                    PostOptionsSchema: FediversePostOptionsSchema,
                    SupportsContentWarning: true,
                    // megalodon's client exposes reblogStatus/deleteStatus for every driver this app
                    // uses (see megalodon.ts).
                    SupportsRepost: true,
                    SupportsDelete: true,
                    // Any account can boost a status from any instance once its own instance has
                    // looked it up by URL (megalodon.ts).
                    RepostNetwork: "fediverse",
                    // Replies read from the status context (megalodon getStatusContext).
                    CommentWatchHours: 168),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
                sp.GetRequiredService<IServiceScopeFactory>()));

        // Instagram: Business Login for Instagram (OAuth2), delegated to the Node connectors
        // service. Requires at least one image/video (RequiresMedia — Instagram has no text-only
        // post type); has no native tags field (hashtags are woven into the caption body); no
        // rating/repost/delete support in this pass. Caption cap is Instagram's documented 2200
        // characters.
        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Instagram",
            new ConnectorDescriptor(
                "Instagram", "Instagram", SupportsTitle: false, SupportsMedia: true, SupportsThreads: false,
                MaxContentLength: 2200, SupportsOAuth: true, SupportsTags: false, RequiresMedia: true),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "SoFurry",
            new ConnectorDescriptor(
                "SoFurry",
                "SoFurry",
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                // The submission description is capped at 2000 characters.
                MaxContentLength: 2000,
                // SoFurry's documented public API (developer.sofurry.com/dev-docs) with an OAuth2
                // authorization-code + PKCE connect flow. The app's client id/secret are operational
                // secrets (SofurryClientId/SofurryClientSecret); refresh tokens keep the connection alive.
                SupportsOAuth: true,
                // Clean/Mature/Adult: Adult and Extreme both map to Adult.
                SupportsRating: true,
                RequiresRating: true,
                // Tags are optional: the site recommends five but enforces none.
                SupportsTags: true,
                // A submission can only be made visible once it has content, so there are no text-only posts.
                RequiresMedia: true,
                PostOptionsSchema: EmbeddedSchema.Load("sofurry-post-options.schema.json")
                // No SupportsRepost/SupportsDelete: the API has no delete or repost endpoint.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "DeviantArt",
            new ConnectorDescriptor(
                "DeviantArt",
                "DeviantArt",
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                // The API documents no cap on artist comments.
                MaxContentLength: null,
                // DeviantArt's documented API (deviantart.readme.io) with an OAuth2 authorization-code
                // + PKCE connect flow. The app's client id/secret are operational secrets
                // (DeviantartClientId/DeviantartClientSecret). Access tokens last an hour, so they are
                // refreshed before use as well as by the sweeper.
                SupportsOAuth: true,
                // General → not mature, Mature → moderate, Adult/Extreme → strict.
                SupportsRating: true,
                RequiresRating: true,
                SupportsTags: true,
                // A post is one Sta.sh upload, so there are no text-only posts.
                RequiresMedia: true,
                PostOptionsSchema: EmbeddedSchema.Load("deviantart-post-options.schema.json"),
                // No SupportsRepost/SupportsDelete: not implemented.
                // Comments read with /comments/deviation (needs the browse scope).
                CommentWatchHours: 168),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Inkbunny",
            new ConnectorDescriptor(
                "Inkbunny",
                "Inkbunny",
                SupportsTitle: true,
                SupportsMedia: true,
                SupportsThreads: false,
                // The API documents no description limit.
                MaxContentLength: null,
                // Inkbunny's documented API (wiki.inkbunny.net/wiki/API). The user enters their password,
                // which the connector swaps for a session ID on first use; the token sweeper then keeps
                // the session alive, since it lapses after several idle days and has no refresh token.
                // Content tags stand in for the rating: General: none; Mature: nudity; Adult: sexual
                // themes; Extreme: sexual themes and strong violence. Tags chosen per post replace them.
                SupportsRating: true,
                RequiresRating: true,
                SupportsTags: true,
                // A submission needs at least one file, so there are no text-only posts.
                RequiresMedia: true,
                SupportsDelete: true,
                PostOptionsSchema: EmbeddedSchema.Load("inkbunny-post-options.schema.json")
                // No SupportsRepost: the API has no repost endpoint.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "LinkedIn",
            new ConnectorDescriptor(
                "LinkedIn",
                "LinkedIn",
                // Member posts have commentary only; titles belong to articles.
                SupportsTitle: false,
                SupportsMedia: true,
                SupportsThreads: false,
                // LinkedIn's post commentary limit.
                MaxContentLength: 3000,
                // OAuth2 authorization-code flow with the self-serve w_member_social scope. The app's
                // client id/secret are operational secrets (LinkedinClientId/LinkedinClientSecret).
                // Tokens last 60 days with no refresh token, so users reconnect when they lapse.
                SupportsOAuth: true,
                // No tags field: hashtags are woven into the body, which the connector turns into
                // LinkedIn hashtags.
                SupportsTags: false,
                SupportsDelete: true
                // No SupportsRepost: resharing as a member isn't documented for w_member_social.
                ),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        services.AddSingleton<IConnector>(sp => new HttpConnector(
            "Studiofed",
            new ConnectorDescriptor(
                "Studiofed",
                "Studiofed",
                // A post is images with a caption; there is no title.
                SupportsTitle: false,
                SupportsMedia: true,
                SupportsThreads: false,
                // Studiofed's default caption cap; the connector checks the server's live limit.
                MaxContentLength: 2200,
                // Studiofed's own client library (@studiofed/client). Like the Fediverse platforms, the
                // app registers on the user's server at connect time, so there are no operator secrets.
                // Access tokens last an hour, so they are refreshed before use as well as by the sweeper.
                SupportsOAuth: true,
                // Optional: General marks the post not sensitive, anything above marks it sensitive.
                // Unset leaves the account's "mark sensitive by default".
                SupportsRating: true,
                // Native tags field.
                SupportsTags: true,
                // Every post needs at least one image.
                RequiresMedia: true,
                PostOptionsSchema: EmbeddedSchema.Load("studiofed-post-options.schema.json"),
                SupportsContentWarning: true,
                SupportsDelete: true,
                // Boosts (client 0.2.0, write:boosts scope). Posts federate, so a Fediverse account can boost
                // one by its link; a Studiofed account boosts only posts on its own server, by id.
                SupportsRepost: true,
                RepostNetwork: "fediverse",
                RepostsByUrl: false,
                // Comments read with the client's comments.list (read scope).
                CommentWatchHours: 168),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<NodeConnectorsOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<HttpConnector>>(),
            sp.GetRequiredService<IServiceScopeFactory>()));

        AddFediverse("Mastodon", "Mastodon", 500);
        AddFediverse("Pleroma", "Pleroma", 5000);
        AddFediverse("Akkoma", "Akkoma", 5000);
        AddFediverse("Friendica", "Friendica", null);
        AddFediverse("Iceshrimp", "Iceshrimp", 3000);
        AddFediverse("GoToSocial", "GoToSocial", 5000);
        AddFediverse("Hometown", "Hometown", 500);
        AddFediverse("Pixelfed", "Pixelfed", 500);

        return services;
    }

    /// <summary>
    /// Registers an <see cref="ISecretsProvider"/> from the Neillans.Adapters.Secrets library based on
    /// the <c>Secrets:Provider</c> configuration value (<c>InMemory</c>, <c>BitWarden</c>,
    /// <c>AzureKeyVault</c>, <c>HashiCorpVault</c> or <c>Infisical</c>). Provider-specific options are
    /// bound from the matching <c>Secrets:{Provider}</c> sub-section. Defaults to <c>InMemory</c> when
    /// unset so local dev works out of the box; deployed stacks select a persistent store (the docker
    /// dev/prod stacks default to <c>Secrets:Provider=HashiCorpVault</c>).
    /// </summary>
    private static void AddSecretsProvider(IServiceCollection services, IConfiguration config)
    {
        var section = config.GetSection("Secrets");
        var providerName = section["Provider"];
        var provider = string.IsNullOrWhiteSpace(providerName)
            ? SecretsProviderType.InMemory
            : Enum.Parse<SecretsProviderType>(providerName, ignoreCase: true);

        switch (provider)
        {
            case SecretsProviderType.InMemory:
                services.AddInMemorySecretsProvider();
                break;

            case SecretsProviderType.BitWarden:
                services.AddBitWardenSecretsProvider(o => section.GetSection("BitWarden").Bind(o));
                break;

            case SecretsProviderType.AzureKeyVault:
                services.AddAzureKeyVaultSecretsProvider(o => section.GetSection("AzureKeyVault").Bind(o));
                break;

            case SecretsProviderType.HashiCorpVault:
                services.AddHashiCorpVaultSecretsProvider(o => section.GetSection("HashiCorpVault").Bind(o));
                break;

            case SecretsProviderType.Infisical:
                services.AddInfisicalSecretsProvider(o => section.GetSection("Infisical").Bind(o));
                break;

            default:
                throw new NotSupportedException($"Unknown secrets provider '{provider}'.");
        }
    }

    /// <summary>Registers the queue consumers for the posting worker.</summary>
    public static IServiceCollection AddPostingConsumers(this IServiceCollection services)
    {
        services.AddHostedService<RabbitMqSubscriber<GenerateTargetCommand>>();
        services.AddHostedService<RabbitMqSubscriber<DeliverTargetCommand>>();
        services.AddHostedService<RabbitMqSubscriber<ExecuteAutomationCommand>>();
        services.AddHostedService<RabbitMqSubscriber<PollCommentsCommand>>();
        services.AddHostedService<PostRetentionSweeper>();
        services.AddHostedService<ConnectorTokenRefreshSweeper>();
        services.AddScoped<PostSchedulerService>();
        services.AddHostedService<PostSchedulerSweeper>();
        services.AddHostedService<PostAutomationSweeper>();
        services.AddHostedService<PostFollowUpSweeper>();
        services.AddHostedService<CommentPollSweeper>();
        return services;
    }
}
