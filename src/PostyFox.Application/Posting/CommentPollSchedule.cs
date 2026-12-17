namespace PostyFox.Application.Posting;

/// <summary>
/// When to next read a delivered post's comments. Polls are frequent while a post is new and spread
/// out as it ages, since most replies come early: every 15 minutes for the first 2 hours, every 30
/// to 6 hours, hourly to a day, every 2 hours to 3 days, then every 4 hours until the platform's
/// watch period (<c>ConnectorDescriptor.CommentWatchHours</c>) ends.
/// </summary>
public static class CommentPollSchedule
{
    private static readonly (TimeSpan AgeUnder, TimeSpan Every)[] Tiers =
    [
        (TimeSpan.FromHours(2), TimeSpan.FromMinutes(15)),
        (TimeSpan.FromHours(6), TimeSpan.FromMinutes(30)),
        (TimeSpan.FromHours(24), TimeSpan.FromHours(1)),
        (TimeSpan.FromHours(72), TimeSpan.FromHours(2)),
    ];

    private static readonly TimeSpan Slowest = TimeSpan.FromHours(4);

    /// <summary>The poll after one at <paramref name="now"/>, or null once it would fall past the watch period.</summary>
    public static DateTimeOffset? Next(DateTimeOffset deliveredAt, DateTimeOffset now, int watchHours)
    {
        var age = now - deliveredAt;
        var every = Slowest;
        foreach (var tier in Tiers)
        {
            if (age >= tier.AgeUnder) continue;
            every = tier.Every;
            break;
        }
        var next = now + every;
        return next - deliveredAt <= TimeSpan.FromHours(watchHours) ? next : null;
    }
}
