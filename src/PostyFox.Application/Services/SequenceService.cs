using Microsoft.EntityFrameworkCore;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Dtos;
using PostyFox.Application.Connectors;
using PostyFox.Application.Posting;
using PostyFox.Application.Resources;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Services;

/// <summary>CRUD for a user's reusable follow-up sequences (issue #36).</summary>
public sealed class SequenceService(IAppDbContext db, IClock clock)
{
    private const int MaxSteps = 50;

    public async Task<IReadOnlyList<SequenceDto>> ListAsync(string userId, CancellationToken ct = default) =>
        await db.Sequences.Where(t => t.UserId == userId)
            .OrderBy(t => t.Name)
            .Select(t => new SequenceDto(t.Id, t.Name, Json.Deserialize<List<SequenceStep>>(t.StepsJson) ?? new()))
            .ToListAsync(ct);

    public async Task<SequenceDto?> GetAsync(string userId, Guid id, CancellationToken ct = default)
    {
        var entity = await db.Sequences.FirstOrDefaultAsync(t => t.UserId == userId && t.Id == id, ct);
        return entity is null ? null : ToDto(entity);
    }

    public async Task<SequenceDto> UpsertAsync(string userId, SequenceUpsertRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Steps is not { Count: > 0 and <= MaxSteps })
            throw new ConnectorValidationException(Messages.SequenceInvalid);
        foreach (var step in request.Steps) PostFollowUpService.Validate(step);

        Sequence? entity = request.Id is { } id
            ? await db.Sequences.FirstOrDefaultAsync(t => t.UserId == userId && t.Id == id, ct)
            : null;

        if (entity is null)
        {
            entity = new Sequence
            {
                Id = request.Id ?? Guid.NewGuid(),
                UserId = userId,
                CreatedAt = clock.UtcNow
            };
            db.Sequences.Add(entity);
        }

        entity.Name = request.Name;
        entity.StepsJson = Json.Serialize(request.Steps);
        entity.UpdatedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);

        return ToDto(entity);
    }

    public async Task<bool> DeleteAsync(string userId, Guid id, CancellationToken ct = default)
    {
        var entity = await db.Sequences.FirstOrDefaultAsync(t => t.UserId == userId && t.Id == id, ct);
        if (entity is null) return false;
        db.Sequences.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private static SequenceDto ToDto(Sequence entity) =>
        new(entity.Id, entity.Name, Json.Deserialize<List<SequenceStep>>(entity.StepsJson) ?? new());
}
