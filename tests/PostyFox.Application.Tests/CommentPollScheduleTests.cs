using PostyFox.Application.Posting;

namespace PostyFox.Application.Tests;

public class CommentPollScheduleTests
{
    private static readonly DateTimeOffset Delivered = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, 15)]       // first poll
    [InlineData(105, 15)]     // 1h45m: still the 15-minute tier
    [InlineData(120, 30)]     // 2h
    [InlineData(359, 30)]
    [InlineData(360, 60)]     // 6h
    [InlineData(1440, 120)]   // 24h
    [InlineData(4320, 240)]   // 72h
    [InlineData(9600, 240)]   // 160h
    public void Interval_lengthens_as_the_post_ages(int ageMinutes, int expectedEveryMinutes)
    {
        var now = Delivered.AddMinutes(ageMinutes);

        Assert.Equal(now.AddMinutes(expectedEveryMinutes), CommentPollSchedule.Next(Delivered, now, 168));
    }

    [Fact]
    public void Stops_once_the_next_poll_would_pass_the_watch_period()
    {
        Assert.Equal(Delivered.AddHours(168), CommentPollSchedule.Next(Delivered, Delivered.AddHours(164), 168));
        Assert.Null(CommentPollSchedule.Next(Delivered, Delivered.AddHours(165), 168));
        Assert.Null(CommentPollSchedule.Next(Delivered, Delivered.AddHours(23.5), 24));
    }

    [Fact]
    public void A_post_polled_on_time_is_read_82_times_in_a_week_and_34_in_a_day()
    {
        static int Count(int watchHours)
        {
            var polls = 0;
            for (var at = CommentPollSchedule.Next(Delivered, Delivered, watchHours); at is { } t;
                 at = CommentPollSchedule.Next(Delivered, t, watchHours))
                polls++;
            return polls;
        }

        Assert.Equal(82, Count(168));
        Assert.Equal(34, Count(24));
    }
}
