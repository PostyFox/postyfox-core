using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;

namespace PostyFox.Infrastructure.Messaging;

/// <summary>
/// Periodically runs due post follow-ups (issue #36). Hosted in the posting worker, polling at the
/// same cadence as <see cref="PostAutomationSweeper"/>.
/// </summary>
public sealed class PostFollowUpSweeper(
    IServiceScopeFactory scopeFactory,
    IOptions<PipelineOptions> options,
    ILogger<PostFollowUpSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, options.Value.AutomationPollSeconds));
        logger.LogInformation("Post follow-up sweeper started: polling every {Seconds}s.", interval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<Guid> due;
                using (var scope = scopeFactory.CreateScope())
                    due = await scope.ServiceProvider.GetRequiredService<PostFollowUpService>().FindDueAsync(stoppingToken);

                // A scope per run: one that fails part-way must not leave its tracked entities behind for the next.
                foreach (var id in due)
                {
                    using var scope = scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<PostFollowUpService>().RunAsync(id, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Post follow-up sweep failed; will retry next interval.");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
