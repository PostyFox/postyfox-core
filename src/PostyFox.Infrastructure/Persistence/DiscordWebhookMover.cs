using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Services;
using PostyFox.Infrastructure.Connectors;

namespace PostyFox.Infrastructure.Persistence;

/// <summary>
/// Moves the webhook of Discord connectors saved before it was a secret field from their config to the
/// secret store. Runs at startup; connectors already moved are skipped.
/// </summary>
public static class DiscordWebhookMover
{
    public static async Task MoveAsync(AppDbContext db, ISecretsProvider secrets, ILogger logger, CancellationToken ct = default)
    {
        var connectors = await db.UserConnectors
            .Where(c => c.ServiceDefinitionId == "DiscordWH" && c.ConfigJson.Contains("Webhook"))
            .ToListAsync(ct);

        foreach (var connector in connectors)
        {
            if (ConnectorJson.Field(connector.ConfigJson, "Webhook") is not { Length: > 0 } webhook) continue;
            try
            {
                var key = UserConnectorService.SecretName(connector.Id, connector.UserId);
                var stored = await secrets.GetSecretAsync(key, ct);
                if (string.IsNullOrEmpty(ConnectorJson.Field(stored, "Webhook")))
                    await secrets.SetSecretAsync(key, new JsonObject { ["Webhook"] = webhook }.ToJsonString(), ct);

                var config = JsonNode.Parse(connector.ConfigJson)!.AsObject();
                config.Remove("Webhook");
                connector.ConfigJson = config.ToJsonString();
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // It keeps working from its config and is tried again at the next start.
                logger.LogWarning(ex, "Couldn't move the webhook of connector {ConnectorId}", connector.Id);
            }
        }
    }
}
