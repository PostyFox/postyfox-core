using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using PostyFox.Api.Post.Tests.Support;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using PostyFox.Infrastructure.Persistence;
using Xunit;

namespace PostyFox.Api.Post.Tests;

public class CommentEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    [Fact]
    public async Task Comments_are_listed_and_unread_until_marked_viewed()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = factory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var post = new Domain.Entities.Post { Id = Guid.NewGuid(), UserId = "dev-user", Title = "Hello", RootStatus = PostRootStatus.Delivered, CreatedAt = now, UpdatedAt = now };
            var target = new PostTarget { Id = Guid.NewGuid(), Platform = "BlueSky", Status = TargetStatus.Delivered, CreatedAt = now, UpdatedAt = now };
            target.Comments.Add(new PostTargetComment { Id = Guid.NewGuid(), ExternalId = "1", AuthorName = "A", Text = "Nice", FetchedAt = now.AddMinutes(-1) });
            post.Targets.Add(target);
            db.Posts.Add(post);
            await db.SaveChangesAsync(ct);
        }

        Assert.Equal(1, (await client.GetFromJsonAsync<UnreadCommentsDto>("/api/posts/comments/unread", ct))!.Count);
        var inbox = await client.GetFromJsonAsync<CommentInboxDto>("/api/posts/comments?platform=BlueSky", ct);
        Assert.Equal("Nice", Assert.Single(inbox!.Items).Text);

        var viewed = await client.PostAsJsonAsync("/api/posts/comments/viewed", new { upTo = inbox.NewestFetchedAt }, ct);

        Assert.Equal(HttpStatusCode.NoContent, viewed.StatusCode);
        Assert.Equal(0, (await client.GetFromJsonAsync<UnreadCommentsDto>("/api/posts/comments/unread", ct))!.Count);
    }
}
