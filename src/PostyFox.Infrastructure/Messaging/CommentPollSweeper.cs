using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;

namespace PostyFox.Infrastructure.Messaging;

/// <summary>
/// Periodically runs <see cref="CommentPollService"/> to enqueue delivered targets due a comment
/// poll. Hosted in the posting worker, the same shape as <see cref="PostAutomationSweeper"/>.
/// </summary>
public sealed class CommentPollSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<PipelineOptions> options,
    ILogger<CommentPollSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.CommentPollSeconds));
        logger.LogInformation("Comment poll sweeper started: polling every {Seconds}s.", interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<CommentPollService>().EnqueueDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Comment poll sweep failed; will retry next interval.");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
