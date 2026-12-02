using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Services;
using PostyFox.Web.Auth;

namespace PostyFox.Api.Core.Endpoints;

public static class SequenceEndpoints
{
    public static void MapSequenceEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/sequences")
            .RequireAuthorization().WithTags("sequences")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("", async (ClaimsPrincipal user, SequenceService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(user.UserId()!, ct)))
        .WithSummary("List sequences")
        .Produces<IReadOnlyList<SequenceDto>>();

        group.MapGet("{id:guid}", async (Guid id, ClaimsPrincipal user, SequenceService svc, CancellationToken ct) =>
            await svc.GetAsync(user.UserId()!, id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound())
        .WithSummary("Get a sequence")
        .Produces<SequenceDto>()
        .Produces(StatusCodes.Status404NotFound);

        group.MapPut("", async (SequenceUpsertRequest body, ClaimsPrincipal user, SequenceService svc, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await svc.UpsertAsync(user.UserId()!, body, ct));
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Create or update a sequence")
        .Produces<SequenceDto>()
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapDelete("{id:guid}", async (Guid id, ClaimsPrincipal user, SequenceService svc, CancellationToken ct) =>
            await svc.DeleteAsync(user.UserId()!, id, ct) ? Results.NoContent() : Results.NotFound())
        .WithSummary("Delete a sequence")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status404NotFound);
    }
}
