using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Services;
using TL;

namespace PostyFox.Infrastructure.Connectors;

/// <summary>
/// MTProto gateway backed by WTelegramClient. Sessions are persisted per user in the object
/// store; interactive login clients are held in-process for the duration of the login flow.
/// </summary>
public sealed class WTelegramGateway(
    IObjectStore objectStore,
    IMediaResolver mediaResolver,
    IServiceScopeFactory scopeFactory,
    ILogger<WTelegramGateway> logger) : ITelegramGateway
{
    private readonly ConcurrentDictionary<string, WTelegram.Client> _loginClients = new();

    private async Task<(int apiId, string apiHash)> ApiAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var secrets = scope.ServiceProvider.GetRequiredService<ISecretsProvider>();
        var id = await secrets.GetSecretAsync(OperationalSecretService.TelegramApiId, ct);
        var hash = await secrets.GetSecretAsync(OperationalSecretService.TelegramApiHash, ct);
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(hash))
            throw new InvalidOperationException("Telegram api id/hash not configured in the secret store");
        return (int.Parse(id!), hash!);
    }

    private async Task<WTelegram.Client> CreateClientAsync(string userId, string phone, CancellationToken ct)
    {
        var (apiId, apiHash) = await ApiAsync(ct);
        logger.LogDebug("Opening Telegram session store ({Store}) for {User}", objectStore.GetType().Name, userId);
        var store = await BlobSessionStore.OpenAsync(objectStore, userId, ct, logger);
        return new WTelegram.Client(what => what switch
        {
            "api_id" => apiId.ToString(),
            "api_hash" => apiHash,
            "phone_number" => phone,
            _ => null
        }, store);
    }

    public async Task<bool> IsAuthenticatedAsync(string userId, string phoneNumber, CancellationToken ct = default)
    {
        try
        {
            using var client = await CreateClientAsync(userId, phoneNumber, ct);
            await client.LoginUserIfNeeded();
            var authenticated = client.UserId != 0;
            logger.LogDebug("Telegram session for {User} authenticated={Authenticated} (UserId={TelegramUserId})", userId, authenticated, client.UserId);
            return authenticated;
        }
        catch (Exception ex)
        {
            logger.LogInformation(ex, "Telegram session for {User} is not authenticated", userId);
            return false;
        }
    }

    public async Task<IReadOnlyList<ConnectorTarget>> ListChatsAsync(string userId, string phoneNumber, CancellationToken ct = default)
    {
        using var client = await CreateClientAsync(userId, phoneNumber, ct);
        await client.LoginUserIfNeeded();
        if (client.UserId == 0) return [];

        var chats = await client.Messages_GetAllChats();
        var result = new List<ConnectorTarget>();
        foreach (var (id, chat) in chats.chats)
            if (chat.IsActive)
                result.Add(new ConnectorTarget(id.ToString(), chat.Title));
        return result;
    }

    public async Task<DeliveryResult> SendAsync(string userId, string phoneNumber, string chatId, string body, IReadOnlyList<MediaRef> media, MediaSpec mediaSpec, CancellationToken ct = default)
    {
        try
        {
            using var client = await CreateClientAsync(userId, phoneNumber, ct);
            await client.LoginUserIfNeeded();
            if (client.UserId == 0) return DeliveryResult.Fail("Telegram session not authenticated");
            if (!long.TryParse(chatId, out var id)) return DeliveryResult.Fail($"Invalid Telegram chat id '{chatId}'");

            var chats = await client.Messages_GetAllChats();
            if (!chats.chats.TryGetValue(id, out var chat))
                return DeliveryResult.Fail($"Chat {chatId} not accessible");

            var peer = chat.ToInputPeer();
            var text = body;
            var entities = client.HtmlToEntities(ref text);

            if (media.Count == 0)
            {
                var message = await client.SendMessageAsync(peer, text, entities: entities);
                return DeliveryResult.Ok(message.id.ToString(), MessageLink(chat, message.id));
            }

            var content = await mediaResolver.ResolveAsync(media, mediaSpec, ct);
            logger.LogDebug("Telegram delivery for {User}: resolved {Count} media item(s) for chat {Chat}", userId, content.Count, chatId);

            if (content.Count == 1)
            {
                using var ms = new MemoryStream(content[0].Data);
                var file = await client.UploadFileAsync(ms, content[0].FileName);
                // Client.SendMediaAsync only auto-detects photo-vs-document from the filename
                // extension when its mimeType parameter is null; passing our resolved content type
                // (as we did before) skips that check entirely and always sends an
                // InputMediaUploadedDocument, i.e. every image arrived in Telegram as a "file"
                // instead of a photo. Build the InputMedia ourselves instead, exactly as the album
                // path below already (correctly) does.
                var msg = await client.SendMessageAsync(peer, text, ToInputMedia(content[0], file), entities: entities);
                return DeliveryResult.Ok(msg.id.ToString(), MessageLink(chat, msg.id));
            }

            // Multiple media → a single grouped album; caption/formatting on the album.
            var album = new List<InputMedia>(content.Count);
            foreach (var m in content)
            {
                using var ms = new MemoryStream(m.Data);
                var file = await client.UploadFileAsync(ms, m.FileName);
                album.Add(ToInputMedia(m, file));
            }
            var messages = await client.SendAlbumAsync(peer, album, text, entities: entities);
            return DeliveryResult.Ok(
                messages.FirstOrDefault()?.id.ToString(),
                messages.FirstOrDefault() is { } first ? MessageLink(chat, first.id) : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram send failed for {User}", userId);
            return DeliveryResult.Fail(ex.Message);
        }
    }

    /// <summary>
    /// The t.me link to a message (https://core.telegram.org/api/links#message-links): public for a chat
    /// with a username, otherwise members-only. Basic groups have no message links.
    /// </summary>
    internal static string? MessageLink(ChatBase chat, int messageId) => chat is not Channel channel
        ? null
        : string.IsNullOrEmpty(channel.MainUsername)
            ? $"https://t.me/c/{channel.id}/{messageId}"
            : $"https://t.me/{channel.MainUsername}/{messageId}";

    /// <summary>
    /// A photo for images, a playable video when the item was probed as video, otherwise a plain
    /// document. Without the video attribute Telegram shows an MP4 as a file to download.
    /// </summary>
    internal static InputMedia ToInputMedia(MediaContent media, InputFileBase file)
    {
        if (media.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            return new InputMediaUploadedPhoto { file = file };
        var document = new InputMediaUploadedDocument { file = file, mime_type = media.ContentType };
        if (media.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) && media.Width is { } w && media.Height is { } h)
            document.attributes =
            [
                new DocumentAttributeVideo
                {
                    flags = DocumentAttributeVideo.Flags.supports_streaming,
                    w = w,
                    h = h,
                    duration = media.DurationSeconds ?? 0,
                },
            ];
        return document;
    }

    public async Task<bool> DeleteMessageAsync(string userId, string phoneNumber, string chatId, int messageId, CancellationToken ct = default)
    {
        try
        {
            using var client = await CreateClientAsync(userId, phoneNumber, ct);
            await client.LoginUserIfNeeded();
            if (client.UserId == 0) return false;
            if (!long.TryParse(chatId, out var id)) return false;

            var chats = await client.Messages_GetAllChats();
            if (!chats.chats.TryGetValue(id, out var chat)) return false;

            // DeleteMessages picks between the plain-chat and channel RPCs internally based on the peer.
            await client.DeleteMessages(chat.ToInputPeer(), messageId);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram delete failed for {User}", userId);
            return false;
        }
    }

    public async Task<TelegramLoginStep> LoginAsync(string userId, string phoneNumber, string? value, CancellationToken ct = default)
    {
        var client = _loginClients.GetOrAdd(userId, _ => CreateClientAsync(userId, phoneNumber, ct).GetAwaiter().GetResult());
        var next = await client.Login(value ?? phoneNumber);
        logger.LogDebug("Telegram login step for {User} returned '{Step}'", userId, next ?? "null");
        switch (next)
        {
            case "verification_code":
                return new TelegramLoginStep(TelegramLoginStep.NeedsCode, "value", "Verification Code");
            case "password":
                return new TelegramLoginStep(TelegramLoginStep.NeedsPassword, "value", "2FA Password");
            default:
                // Session state is persisted eagerly by BlobSessionStore on every write (see its
                // remarks). Dispose here only tears down the client/network resources, it does not
                // itself trigger persistence.
                if (_loginClients.TryRemove(userId, out var done)) done.Dispose();
                logger.LogInformation("Telegram login completed for {User}", userId);
                return new TelegramLoginStep(TelegramLoginStep.Complete);
        }
    }
}
