using Microsoft.EntityFrameworkCore;
using PostyFox.Domain.Entities;
using PostyFox.Infrastructure.Connectors;

namespace PostyFox.Infrastructure.Persistence;

/// <summary>
/// Seeds the platform catalogue (equivalent to the legacy AvailableServices table). Only
/// DiscordWH has a working connector in Phase 2; the others are catalogue entries whose
/// connectors land in Phase 3.
/// </summary>
public static class ServiceDefinitionSeeder
{
    // Config/secret schemas are JSON objects keyed by field name; each value is a *field descriptor*
    // carrying both presentation (label/help/placeholder/type/link) and validation (required/pattern/
    // message/min-maxLength) metadata. The frontend renders + pre-validates from these; the server
    // enforces the validation keys authoritatively (see ConfigSchemaValidator). Adding/changing a
    // field's behaviour is a server-only change: the client needs no edits.

    // The URL carries its own token, so it is kept with the secrets.
    private const string DiscordSecureSchema = $$"""
        { "Webhook": {
            "label": "Webhook URL", "type": "password", "required": true,
            "pattern": "{{DiscordWebhook.Pattern}}",
            "message": "Enter the webhook URL as copied from Discord.",
            "placeholder": "https://discord.com/api/webhooks/…",
            "help": "Server Settings → Integrations → Webhooks → New Webhook → Copy URL.",
            "link": { "href": "https://support.discord.com/hc/en-us/articles/228383668-Intro-to-Webhooks", "text": "How to create a webhook" }
        } }
        """;

    private const string TelegramSchema = """
        { "PhoneNumber": {
            "label": "Phone number", "type": "tel", "required": true,
            "placeholder": "+1234567890",
            "help": "The phone number of the Telegram account to post as."
          } 
        }
        """;

    // Bluesky handles must NOT carry a leading "@": the AT Protocol handle resolver rejects it.
    private const string BlueSkyConfigSchema = """
        { "Handle": {
            "label": "Handle", "required": true,
            "placeholder": "yourname.bsky.social",
            "help": "Your Bluesky handle.",
            "pattern": "^[^@]",
            "message": "Enter your handle without a leading “@” (e.g. yourname.bsky.social)."
          },
          "Languages": {
            "label": "Default languages",
            "placeholder": "en",
            "help": "Up to three language codes added to every post unless the post sets its own. Bluesky uses them for feeds and translation.",
            "pattern": "^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*( *, *[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*){0,2}$",
            "message": "Enter up to three language codes separated by commas, e.g. en, pt-BR."
          } }
        """;

    // Optional since Bluesky connects with OAuth; an app password still works instead.
    private const string BlueSkySecureSchema = """
        { "AppPassword": {
            "label": "App password", "type": "password",
            "help": "Optional: use Connect instead. If you prefer an app password, create a dedicated one, never your main password.",
            "link": { "href": "https://bsky.app/settings/app-passwords", "text": "bsky.app/settings/app-passwords" }
        } }
        """;

    private const string TumblrSchema = """
        { "Username": {
            "label": "Blog username", "required": true,
            "placeholder": "yourblog",
            "help": "The Tumblr blog to post to."
        } }
        """;

    // Business Login for Instagram carries no per-account config (no instance URL/username to
    // enter): the connect (OAuth) flow itself determines which Instagram business/creator account
    // is linked, so there is nothing for the user to fill in here.
    private const string InstagramConfigSchema = "{}";

    // SoFurry's account comes from its OAuth2 connect flow, and the category, privacy and folders are
    // chosen per submission (see the connector descriptor's PostOptionsSchema).
    private const string SofurryConfigSchema = "{}";

    // DeviantArt's account comes from its OAuth2 connect flow, and the publish mode, gallery folders
    // and AI flags are chosen per submission (see the connector descriptor's PostOptionsSchema).
    private const string DeviantartConfigSchema = "{}";

    // FurAffinity's connector holds nothing but the account itself: it authenticates from a browser
    // session handed over by PostyFox Connect, and its category/species/gender/folder choices belong
    // to an individual submission, not the account. Those live on the connector descriptor's
    // PostOptionsSchema and are chosen in the compose form (see ConnectorDescriptor.PostOptionsSchema).
    private const string FurAffinityConfigSchema = "{}";

    // Same reasoning as FurAffinity: authenticates from a handed-over browser session, and its
    // character/artist/privacy choices belong to an individual upload, not the account. Those live on
    // the connector descriptor's PostOptionsSchema.
    private const string ToyhouseConfigSchema = "{}";

    // X authenticates from a handed-over browser session and has nothing to configure per account.
    private const string XConfigSchema = "{}";

    // Same reasoning again: browser-session auth, and the audience is chosen per post (see the
    // connector descriptor's PostOptionsSchema).
    private const string KofiConfigSchema = "{}";

    // Same again for Artconomy: browser-session auth, and artist credit/privacy/comments are chosen per
    // post (see the connector descriptor's PostOptionsSchema).
    private const string ArtconomyConfigSchema = "{}";

    // Inkbunny logs in with the account's username and password. The connector swaps the password for
    // a session ID the first time it is used and keeps only that (Inkbunny's API docs ask clients not to
    // keep the password); type, content tags and visibility are chosen per submission (see the
    // connector descriptor's PostOptionsSchema).
    private const string InkbunnyConfigSchema = """
        { "Username": {
            "label": "Username", "required": true,
            "placeholder": "yourname",
            "help": "Your Inkbunny username."
        } }
        """;

    private const string InkbunnySecureSchema = """
        { "Password": {
            "label": "Password", "type": "password", "required": true,
            "help": "Turn on \"Enable API Access\" in your Inkbunny account settings first. PostyFox uses the password once to start a session, then deletes it and keeps only the session.",
            "link": { "href": "https://inkbunny.net/account.php", "text": "Inkbunny account settings" }
        } }
        """;

    // Shared by every Fediverse platform (Mastodon, Pleroma, Pixelfed, …). The connect (OAuth/MiAuth)
    // flow yields the access token, so there is no user-facing secure schema. https:// is added
    // automatically when the scheme is omitted.
    private const string FediverseSchema = """
        { "InstanceUrl": {
            "label": "Instance URL", "type": "url", "required": true,
            "placeholder": "https://your.instance",
            "help": "The URL of the server your account is on."
        } }
        """;

    // Studiofed registers PostyFox on the user's server at connect time, like the Fediverse platforms,
    // so the instance URL is the only setting; the connect flow yields the tokens.
    private const string StudiofedSchema = """
        { "InstanceUrl": {
            "label": "Server URL", "type": "url", "required": true,
            "placeholder": "https://your.studiofed.server",
            "help": "The URL of the Studiofed server your account is on."
        } }
        """;

    public static readonly ServiceDefinition[] Definitions =
    [
        new() { Id = "DiscordWH", Name = "Discord Web Hook", Platform = "DiscordWH", Enabled = true,
                ConfigSchema = "{}", SecureConfigSchema = DiscordSecureSchema },
        new() { Id = "Telegram", Name = "Telegram", Platform = "Telegram", Enabled = true,
                ConfigSchema = TelegramSchema },
        new() { Id = "BlueSky", Name = "BlueSky", Platform = "BlueSky", Enabled = true,
                ConfigSchema = BlueSkyConfigSchema, SecureConfigSchema = BlueSkySecureSchema },
        // Tumblr credentials are obtained via the OAuth "connect" flow (SupportsOAuth), not entered
        // by hand, so there is no user-facing secure config schema.
        new() { Id = "Tumblr", Name = "Tumblr", Platform = "Tumblr", Enabled = true,
                ConfigSchema = TumblrSchema, SecureConfigSchema = null },
        new() { Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true,
                ConfigSchema = FurAffinityConfigSchema, SecureConfigSchema = null },
        new() { Id = "Toyhouse", Name = "Toyhouse", Platform = "Toyhouse", Enabled = true,
                ConfigSchema = ToyhouseConfigSchema, SecureConfigSchema = null },
        new() { Id = "X", Name = "X", Platform = "X", Enabled = true,
                ConfigSchema = XConfigSchema, SecureConfigSchema = null },

        new() { Id = "Kofi", Name = "Ko-fi", Platform = "Kofi", Enabled = true,
                ConfigSchema = KofiConfigSchema, SecureConfigSchema = null },
        new() { Id = "Artconomy", Name = "Artconomy", Platform = "Artconomy", Enabled = true,
                ConfigSchema = ArtconomyConfigSchema, SecureConfigSchema = null },
        // Instagram credentials come from the "Business Login for Instagram" OAuth flow
        // (SupportsOAuth), not entered by hand, so there is no user-facing secure config schema.
        new() { Id = "Instagram", Name = "Instagram", Platform = "Instagram", Enabled = true,
                ConfigSchema = InstagramConfigSchema, SecureConfigSchema = null },
        // SoFurry credentials come from its OAuth2 "connect" flow (SupportsOAuth), not entered by hand.
        new() { Id = "SoFurry", Name = "SoFurry", Platform = "SoFurry", Enabled = true,
                ConfigSchema = SofurryConfigSchema, SecureConfigSchema = null },
        // DeviantArt credentials come from its OAuth2 "connect" flow (SupportsOAuth), not entered by hand.
        new() { Id = "DeviantArt", Name = "DeviantArt", Platform = "DeviantArt", Enabled = true,
                ConfigSchema = DeviantartConfigSchema, SecureConfigSchema = null },
        new() { Id = "Inkbunny", Name = "Inkbunny", Platform = "Inkbunny", Enabled = true,
                ConfigSchema = InkbunnyConfigSchema, SecureConfigSchema = InkbunnySecureSchema },
        // LinkedIn credentials come from its OAuth2 "connect" flow (SupportsOAuth); the member's feed is
        // the only target, so there is nothing to configure either.
        new() { Id = "LinkedIn", Name = "LinkedIn", Platform = "LinkedIn", Enabled = true,
                ConfigSchema = "{}", SecureConfigSchema = null },
        // Studiofed credentials come from its OAuth2 "connect" flow (SupportsOAuth), not entered by hand.
        new() { Id = "Studiofed", Name = "Studiofed", Platform = "Studiofed", Enabled = true,
                ConfigSchema = StudiofedSchema, SecureConfigSchema = null },
        // Fediverse platforms: credentials come from the OAuth/MiAuth "connect" flow (SupportsOAuth),
        // not entered by hand, so there is no user-facing secure config schema. All share one config
        // schema (just the instance URL); the connector auto-detects the server software at connect.
        new() { Id = "Mastodon", Name = "Mastodon", Platform = "Mastodon", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Pleroma", Name = "Pleroma", Platform = "Pleroma", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Akkoma", Name = "Akkoma", Platform = "Akkoma", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Friendica", Name = "Friendica", Platform = "Friendica", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        // Firefish is dead upstream and has no backing connector any more (see
        // ServiceCollectionExtensions.AddInfrastructure) - kept as a disabled catalogue entry rather
        // than deleted outright so existing deployments that already seeded this row get it flipped
        // off cleanly (SeedAsync updates rows already present) instead of left dangling.
        new() { Id = "Firefish", Name = "Firefish", Platform = "Firefish", Enabled = false,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Iceshrimp", Name = "Iceshrimp", Platform = "Iceshrimp", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "GoToSocial", Name = "GoToSocial", Platform = "GoToSocial", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Hometown", Name = "Hometown", Platform = "Hometown", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
        new() { Id = "Pixelfed", Name = "Pixelfed", Platform = "Pixelfed", Enabled = true,
                ConfigSchema = FediverseSchema, SecureConfigSchema = null },
    ];

    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        foreach (var def in Definitions)
        {
            var existing = await db.ServiceDefinitions.FirstOrDefaultAsync(s => s.Id == def.Id, ct);
            if (existing is null)
            {
                db.ServiceDefinitions.Add(def);
            }
            else
            {
                existing.Name = def.Name;
                existing.Platform = def.Platform;
                existing.Enabled = def.Enabled;
                existing.ConfigSchema = def.ConfigSchema;
                existing.SecureConfigSchema = def.SecureConfigSchema;
            }
        }
        await db.SaveChangesAsync(ct);
    }
}
