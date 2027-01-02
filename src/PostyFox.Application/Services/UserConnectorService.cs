using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Resources;
using PostyFox.Domain.Enums;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Services;

public sealed class UserConnectorService(IAppDbContext db, ISecretsProvider secrets, IClock clock)
{
    /// <summary>Secret store key for a connector's secure config.</summary>
    public static string SecretName(Guid connectorId, string userId) => $"conn-{connectorId:N}-{userId}";

    public async Task<IReadOnlyList<UserConnectorDto>> ListAsync(string userId, CancellationToken ct = default) =>
        await db.UserConnectors.Where(c => c.UserId == userId)
            .Include(c => c.ServiceDefinition)
            .OrderBy(c => c.DisplayName)
            .Select(c => new UserConnectorDto(c.Id, c.ServiceDefinitionId,
                c.ServiceDefinition!.Platform, c.DisplayName, c.ConfigJson, c.Enabled, c.DefaultIncludeTags, c.DefaultRating,
                c.CredentialSource))
            .ToListAsync(ct);

    public async Task<UserConnectorDto?> GetAsync(string userId, Guid id, CancellationToken ct = default) =>
        await db.UserConnectors.Where(c => c.UserId == userId && c.Id == id)
            .Include(c => c.ServiceDefinition)
            .Select(c => new UserConnectorDto(c.Id, c.ServiceDefinitionId,
                c.ServiceDefinition!.Platform, c.DisplayName, c.ConfigJson, c.Enabled, c.DefaultIncludeTags, c.DefaultRating,
                c.CredentialSource))
            .FirstOrDefaultAsync(ct);

    public async Task<UserConnectorDto?> UpsertAsync(string userId, UserConnectorUpsertRequest request, CancellationToken ct = default)
    {
        var def = await db.ServiceDefinitions.FirstOrDefaultAsync(s => s.Id == request.ServiceDefinitionId, ct);
        if (def is null) return null;

        // Enforce the field descriptors declared on the service definition. The client runs the same
        // checks for fast feedback, but this is the authoritative gate (throws → 400 with the message).
        if (ConfigSchemaValidator.Validate(def.ConfigSchema, request.ConfigJson) is { } configError)
            throw new ConnectorValidationException(configError);
        // Secrets are only present when the user actually (re)entered them: a blank payload means
        // "keep the stored secret unchanged", so there is nothing to validate in that case.
        if (!string.IsNullOrWhiteSpace(request.SecureConfigJson)
            && ConfigSchemaValidator.Validate(def.SecureConfigSchema, request.SecureConfigJson) is { } secretError)
            throw new ConnectorValidationException(secretError);

        UserConnector? entity = request.Id is { } id
            ? await db.UserConnectors.FirstOrDefaultAsync(c => c.UserId == userId && c.Id == id, ct)
            : null;

        if (entity is null)
        {
            entity = new UserConnector
            {
                Id = request.Id ?? Guid.NewGuid(),
                UserId = userId,
                CreatedAt = clock.UtcNow
            };
            db.UserConnectors.Add(entity);
        }
        else if (entity.ServiceDefinitionId != request.ServiceDefinitionId)
        {
            throw new ConnectorValidationException(Messages.ConnectorPlatformFixed);
        }

        // The stored sign-in belongs to the server it was made on, so a new server needs a new one. Blanked
        // before the new address is saved, and not just deleted: some secret stores can't delete.
        if (request.Id is not null && Server(entity.ConfigJson) is { } server && server != Server(request.ConfigJson))
        {
            await secrets.SetSecretAsync(SecretName(entity.Id, userId), "{}", ct);
            await secrets.TryDeleteSecretAsync(SecretName(entity.Id, userId), ct);
            entity.CredentialSource = null;
        }

        entity.ServiceDefinitionId = request.ServiceDefinitionId;
        entity.DisplayName = request.DisplayName;
        entity.ConfigJson = request.ConfigJson;
        entity.Enabled = request.Enabled;
        entity.DefaultIncludeTags = request.DefaultIncludeTags;
        entity.DefaultRating = request.DefaultRating;
        if (!string.IsNullOrWhiteSpace(request.SecureConfigJson)) entity.CredentialSource = CredentialSource.Manual;
        entity.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(request.SecureConfigJson))
            await secrets.SetSecretAsync(SecretName(entity.Id, userId), request.SecureConfigJson, ct);

        return new UserConnectorDto(entity.Id, entity.ServiceDefinitionId, def.Platform, entity.DisplayName,
            entity.ConfigJson, entity.Enabled, entity.DefaultIncludeTags, entity.DefaultRating, entity.CredentialSource);
    }

    /// <summary>The server a self-hosted platform's connector points at, in a comparable form. Null without one.</summary>
    private static string? Server(string configJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("InstanceUrl", out var v) || v.ValueKind != JsonValueKind.String)
                return null;
            var url = v.GetString()!.Trim().TrimEnd('/').ToLowerInvariant();
            return url.StartsWith("https://", StringComparison.Ordinal) ? url[8..]
                : url.StartsWith("http://", StringComparison.Ordinal) ? url[7..]
                : url;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<bool> DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        var entity = await db.UserConnectors.FirstOrDefaultAsync(c => c.UserId == userId && c.Id == id, ct);
        if (entity is null) return false;
        db.UserConnectors.Remove(entity);
        await db.SaveChangesAsync(ct);
        await secrets.TryDeleteSecretAsync(SecretName(id, userId), ct);
        return true;
    }
}
