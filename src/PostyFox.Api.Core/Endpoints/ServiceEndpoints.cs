using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Services;
using PostyFox.Web.Auth;
using PostyFox.Application.Resources;

namespace PostyFox.Api.Core.Endpoints;

public static class ServiceEndpoints
{
    public static void MapServiceEndpoints(this IEndpointRouteBuilder app)
    {
        var catalog = app.MapGroup("/api/services")
            .RequireAuthorization().WithTags("services")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        catalog.MapGet("", async (ServiceCatalogService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(ct)))
        .WithSummary("List available platform definitions")
        .Produces<IReadOnlyList<ServiceDefinitionDto>>();

        catalog.MapGet("{id}", async (string id, ServiceCatalogService svc, CancellationToken ct) =>
            await svc.GetAsync(id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound())
        .WithSummary("Get a platform definition")
        .Produces<ServiceDefinitionDto>()
        .Produces(StatusCodes.Status404NotFound);

        var connectors = app.MapGroup("/api/connectors")
            .RequireAuthorization().WithTags("connectors")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        connectors.MapGet("", async (ClaimsPrincipal user, UserConnectorService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(user.UserId()!, ct)))
        .WithSummary("List the user's configured connectors")
        .Produces<IReadOnlyList<UserConnectorDto>>();

        connectors.MapGet("{id:guid}", async (Guid id, ClaimsPrincipal user, UserConnectorService svc, CancellationToken ct) =>
            await svc.GetAsync(user.UserId()!, id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound())
        .WithSummary("Get a configured connector")
        .Produces<UserConnectorDto>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapPut("", async (UserConnectorUpsertRequest body, ClaimsPrincipal user, UserConnectorService svc, CancellationToken ct) =>
        {
            try
            {
                return await svc.UpsertAsync(user.UserId()!, body, ct) is { } dto
                    ? Results.Ok(dto)
                    : Results.BadRequest(new { error = Messages.UnknownServiceDefinition });
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Create or update a connector")
        .WithDescription("Non-secret config is stored in the database; SecureConfigJson is written to the secret store.")
        .Produces<UserConnectorDto>()
        .ProducesProblem(StatusCodes.Status400BadRequest);

        connectors.MapDelete("{id:guid}", async (Guid id, ClaimsPrincipal user, UserConnectorService svc, CancellationToken ct) =>
            await svc.DeleteAsync(user.UserId()!, id, ct) ? Results.NoContent() : Results.NotFound())
        .WithSummary("Delete a connector")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapGet("{id:guid}/authenticated", async (Guid id, ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
            await svc.IsAuthenticatedAsync(user.UserId()!, id, ct) is { } state ? Results.Ok(state) : Results.NotFound())
        .WithSummary("Check whether a connector is authenticated with its platform")
        .Produces<AuthState>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapGet("{id:guid}/targets", async (Guid id, ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
            await svc.ListTargetsAsync(user.UserId()!, id, ct) is { } targets ? Results.Ok(targets) : Results.NotFound())
        .WithSummary("List the delivery targets available on a connector")
        .WithDescription("Fetched live from the platform (e.g. a Telegram account's chats). For connectors that support multiple targets, pick from this list which ones to expose via PUT .../destinations.")
        .Produces<IReadOnlyList<ConnectorTarget>>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapGet("{id:guid}/destinations", async (Guid id, ClaimsPrincipal user, ConnectorDestinationService svc, CancellationToken ct) =>
            await svc.ListAsync(user.UserId()!, id, ct) is { } destinations ? Results.Ok(destinations) : Results.NotFound())
        .WithSummary("List the destinations exposed for posting under a connector")
        .WithDescription("For connectors that support multiple targets (e.g. Telegram), these are the chats/channels the compose form offers as individually selectable destinations.")
        .Produces<IReadOnlyList<ConnectorDestinationDto>>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapPut("{id:guid}/destinations", async (Guid id, SetConnectorDestinationsRequest body, ClaimsPrincipal user, ConnectorDestinationService svc, CancellationToken ct) =>
            await svc.SetAsync(user.UserId()!, id, body.Destinations ?? [], ct) is { } destinations
                ? Results.Ok(destinations)
                : Results.BadRequest(new { error = Messages.UnknownMultiTargetConnector }))
        .WithSummary("Replace the destinations exposed for posting under a connector")
        .WithDescription("Pass the full desired set (matched by ExternalId): entries not included are removed, new ones are added, and names are refreshed.")
        .Produces<IReadOnlyList<ConnectorDestinationDto>>()
        .ProducesProblem(StatusCodes.Status400BadRequest);

        connectors.MapGet("destinations", async (ClaimsPrincipal user, ConnectorDestinationService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAllAsync(user.UserId()!, ct)))
        .WithSummary("List every destination the user has exposed across all their connectors")
        .WithDescription("Flattened with each destination's owning connector, for the compose form to build its full set of selectable delivery targets.")
        .Produces<IReadOnlyList<ConnectorDestinationSummaryDto>>();

        connectors.MapGet("{id:guid}/limits", async (Guid id, ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
            await svc.GetLimitsAsync(user.UserId()!, id, ct) is { } limits ? Results.Ok(limits) : Results.NotFound())
        .WithSummary("Report a connector's limits (character/attachment caps, image/video size caps; live per-instance where supported)")
        .Produces<ConnectorLimits>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapPost("media-check", async (MediaCheckRequest body, ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.CheckMediaAsync(
                user.UserId()!, body.ConnectorIds ?? [], body.FileSize, body.MimeType ?? "",
                body.Width, body.Height, ct)))
        .WithSummary("Check media file compatibility across connectors")
        .WithDescription("Given a file's size, MIME type, and (for images) pixel dimensions, returns per-connector analysis: whether the file exceeds the platform's size or dimension cap and will be resized/transcoded before delivery. Use this to surface 'file too large, will be resized' warnings in the compose UI before submitting a post.")
        .Produces<IReadOnlyList<MediaCheckResultItem>>();

        connectors.MapPost("{id:guid}/telegram/login", async (Guid id, TelegramLoginBody body, ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
            await svc.TelegramLoginAsync(user.UserId()!, id, body?.Value, ct) is { } step ? Results.Ok(step) : Results.NotFound())
        .WithSummary("Advance the Telegram MTProto login flow")
        .WithDescription("Call repeatedly, supplying the requested value (verification code, then 2FA password) until Status is 'complete'.")
        .Produces<TelegramLoginStep>()
        .Produces(StatusCodes.Status404NotFound);

        connectors.MapPost("{id:guid}/oauth/start", async (Guid id, ClaimsPrincipal user, ConnectorOperationsService svc, IConfiguration cfg, HttpRequest req, CancellationToken ct) =>
        {
            var url = await svc.StartOAuthAsync(user.UserId()!, id, OAuthCallbackUrl(cfg, req), user.CallerUserId(), ct);
            return url is null
                ? Results.BadRequest(new { error = Messages.OAuthNotAvailable })
                : Results.Ok(new { authorizeUrl = url });
        })
        .WithSummary("Begin the OAuth connect flow for a connector")
        .WithDescription("Returns the provider authorise URL to open in the browser; the provider then calls back to /api/connectors/oauth/callback.")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        // --- PostyFox Connect (browser extension) ------------------------------------------------
        // The extension presents the user's PostyFox session, so these two calls are all it needs:
        // discover what can be paired, then post the cookies. No pairing token changes hands.
        connectors.MapGet("cookie-pairing/targets", async (
            ClaimsPrincipal user,
            ConnectorCookiePairingService svc,
            CancellationToken ct) =>
            Results.Ok(await svc.ListTargetsAsync(user.UserId()!, ct)))
        .WithSummary("List the sites a browser client can hand a session to")
        .WithDescription("One entry per cookie-authenticated platform, carrying the connector to update (null when the user has none yet), the site's login URL, and the cookie names to collect.")
        .Produces<IReadOnlyList<CookiePairingTargetDto>>();

        connectors.MapPost("cookie-pairing/pair", async (
            CookiePairingRequest body,
            ClaimsPrincipal user,
            ConnectorCookiePairingService svc,
            CancellationToken ct) =>
        {
            var result = await svc.PairAsync(
                user.UserId()!, body.Platform, body.ConnectorId, body.Cookies, body.UserAgent, ct);
            return result.Outcome switch
            {
                ConnectorCookiePairOutcome.Connected =>
                    Results.Ok(new { connectorId = result.ConnectorId, displayName = result.DisplayName }),
                ConnectorCookiePairOutcome.AmbiguousConnector =>
                    Results.BadRequest(new { error = Messages.SeveralConnectorsMatchSite }),
                ConnectorCookiePairOutcome.InvalidCookies =>
                    Results.BadRequest(new { error = Messages.SessionCookiesNotSupplied }),
                _ => Results.BadRequest(new { error = Messages.CookiesNotSupported })
            };
        })
        .WithSummary("Connect a site session collected by a browser client")
        .WithDescription("Stores only the cookie names the platform declares. Omit connectorId to use the user's sole connector for the platform, or to create one when they have none.")
        .Produces(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        connectors.MapPost("{id:guid}/cookie-pairing/start", async (
            Guid id,
            ClaimsPrincipal user,
            ConnectorCookiePairingService svc,
            CancellationToken ct) =>
            await svc.StartAsync(user.UserId()!, id, ct) is { } pairing
                ? Results.Ok(pairing)
                : Results.BadRequest(new { error = Messages.CookiePairingNotAvailable }))
        .WithSummary("Create a one-use browser-extension pairing token")
        .WithDescription("The token expires after five minutes and can connect only the selected scraper-backed connector.")
        .Produces<ConnectorCookiePairingStart>()
        .ProducesProblem(StatusCodes.Status400BadRequest);

        // Provider redirect target. The user still carries the oauth2-proxy session, so this is an
        // authenticated request; correlation to the connector is via the stashed request token.
        connectors.MapGet("oauth/callback", async (
            // OAuth1 (Tumblr): oauth_token/oauth_verifier. OAuth2 (Mastodon): state/code.
            // Misskey-family MiAuth (e.g. Iceshrimp): the redirect echoes the session token (token/session) and
            // there is no verifier: the stored session token is exchanged for the access token.
            [FromQuery(Name = "oauth_token")] string? oauthToken,
            [FromQuery(Name = "oauth_verifier")] string? oauthVerifier,
            [FromQuery(Name = "state")] string? state,
            [FromQuery(Name = "code")] string? code,
            [FromQuery(Name = "token")] string? token,
            [FromQuery(Name = "session")] string? session,
            // RFC 9207 issuer, which atproto (Bluesky) requires the client to check.
            [FromQuery(Name = "iss")] string? iss,
            ClaimsPrincipal user, ConnectorOperationsService svc, CancellationToken ct) =>
        {
            // Correlation key stashed at start; verifier is optional (absent for MiAuth).
            var requestToken = FirstNonEmpty(oauthToken, state, token, session);
            var verifier = FirstNonEmpty(oauthVerifier, code) ?? "";
            var ok = !string.IsNullOrEmpty(requestToken)
                && await svc.CompleteOAuthAsync(user.CallerUserId()!, requestToken!, verifier, iss, ct);
            return Results.Content(OAuthCallbackHtml(ok), "text/html");
        })
        .WithSummary("OAuth provider callback: completes the connect flow and closes the popup");

        // Bluesky's authorisation servers fetch these: the client_id is the metadata URL, and the JWKS
        // verifies PostyFox's client assertions. Public by design (oauth2-proxy skips auth on them).
        app.MapGet("/api/connectors/oauth/bluesky/{document}.json", async (
            string document, IConnectorRegistry registry, HttpResponse response, CancellationToken ct) =>
        {
            if (document is not ("client-metadata" or "jwks")
                || !registry.TryGet("BlueSky", out var connector) || connector is not IOAuthClientDocuments docs)
                return Results.NotFound();
            string? json;
            try { json = await docs.GetOAuthClientDocumentAsync(document, ct); }
            catch (HttpRequestException) { json = null; } // connectors-node unreachable
            if (json is null) return Results.Problem("Bluesky OAuth is not available", statusCode: StatusCodes.Status503ServiceUnavailable);
            response.Headers.CacheControl = "public, max-age=300";
            return Results.Content(json, "application/json");
        })
        .AllowAnonymous()
        .WithTags("connectors")
        .WithSummary("Bluesky OAuth client metadata and JWKS")
        .WithDescription("Public atproto OAuth client documents: `client-metadata` (the client_id URL) and `jwks` (public signing keys).");

        // Anonymous companion to the token handshake below: a browser client with no PostyFox session
        // still needs to know which cookies to collect. Platform metadata only, no user context.
        app.MapGet("/api/connectors/cookie-pairing/sites", async (
            ConnectorCookiePairingService svc,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.AccessControlAllowOrigin = "*";
            return Results.Ok(await svc.ListSitesAsync(ct));
        })
        .AllowAnonymous()
        .WithTags("connectors")
        .WithSummary("List the cookie-authenticated sites this deployment supports")
        .WithDescription("Public platform metadata: the site URL, login URL, and cookie names a browser client should collect. Use /cookie-pairing/targets instead when the caller has a PostyFox session.")
        .Produces<IReadOnlyList<CookiePairingTargetDto>>();

        app.MapPost("/api/connectors/cookie-pairing/complete", async (
            CookiePairingCompleteBody body,
            ConnectorCookiePairingService svc,
            HttpResponse response,
            CancellationToken ct) =>
        {
            response.Headers.AccessControlAllowOrigin = "*";
            return
            await svc.CompleteAsync(body.PairingToken ?? "", body.Cookies, body.UserAgent, ct) switch
            {
                ConnectorCookiePairingOutcome.Completed => Results.NoContent(),
                ConnectorCookiePairingOutcome.InvalidCookies =>
                    Results.BadRequest(new { error = Messages.SessionCookiesNotSupplied }),
                _ => Results.BadRequest(new { error = Messages.PairingTokenInvalid })
            };
        })
        .AllowAnonymous()
        .WithTags("connectors")
        .WithSummary("Complete a browser-extension cookie pairing")
        .WithDescription("Consumes a short-lived one-use token and stores only the required website session cookies.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapMethods(
            "/api/connectors/cookie-pairing/complete",
            ["OPTIONS"],
            (HttpResponse response) =>
            {
                response.Headers.AccessControlAllowOrigin = "*";
                response.Headers.AccessControlAllowMethods = "POST, OPTIONS";
                response.Headers.AccessControlAllowHeaders = "Content-Type";
                return Results.NoContent();
            })
        .AllowAnonymous()
        .ExcludeFromDescription();
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

    private static string OAuthCallbackUrl(IConfiguration cfg, HttpRequest req)
    {
        // Must match the provider app's registered callback exactly, so prefer explicit config.
        var baseUrl = cfg["OAuth:CallbackBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = $"{req.Scheme}://{req.Host}";
        return $"{baseUrl.TrimEnd('/')}/api/connectors/oauth/callback";
    }

    private static string OAuthCallbackHtml(bool ok)
    {
        var okJs = ok ? "true" : "false";
        var msg = ok ? "Connected — you can close this window." : "Connection failed. Please try again.";
        return $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>PostyFox</title></head>
            <body style="font-family:sans-serif;padding:2rem;text-align:center">
            <script>
            (function () {
              var ok = {{okJs}};
              try { if (window.opener) window.opener.postMessage({ type: 'postyfox-oauth', ok: ok }, window.location.origin); } catch (e) {}
              if (window.opener) { window.close(); }
              else { window.location.replace('/connectors?oauth=' + (ok ? 'success' : 'error')); }
            })();
            </script>
            <p>{{msg}}</p></body></html>
            """;
    }

    public sealed record TelegramLoginBody(string? Value);
    public sealed record CookiePairingCompleteBody(
        string? PairingToken,
        IReadOnlyDictionary<string, string>? Cookies,
        /// <summary>
        /// The pairing browser's own User-Agent (<c>navigator.userAgent</c>), so server-side requests
        /// replaying these cookies match the identity Cloudflare (and similar bot checks) associated
        /// with the challenge that was solved to obtain them. Optional for older clients.
        /// </summary>
        string? UserAgent = null);

    /// <summary>
    /// Direct pairing from a browser client holding the user's PostyFox session. Identify the target
    /// by <paramref name="ConnectorId"/>, or by <paramref name="Platform"/> alone to let the server
    /// resolve (or create) the connector.
    /// </summary>
    public sealed record CookiePairingRequest(
        string? Platform,
        Guid? ConnectorId,
        IReadOnlyDictionary<string, string>? Cookies,
        /// <summary>The pairing browser's own User-Agent; see <see cref="CookiePairingCompleteBody"/>.</summary>
        string? UserAgent = null);
}
