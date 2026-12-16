using System.Collections.Concurrent;
using Xunit;

namespace Index2SP.Tests;

public class TimerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("index2sp-timers").FullName;
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly BlockingCollection<string> _said = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private TimerManager Create() => new(_dir, new Logger(), m => { _said.Add(m); return Task.CompletedTask; }, () => _now);

    private string Said() => _said.TryTake(out var m, 5000) ? m : throw new TimeoutException("nothing announced");

    private void Advance(TimerManager timers, double seconds)
    {
        _now += TimeSpan.FromSeconds(seconds);
        timers.Tick();
    }

    [Theory]
    [InlineData("Set a timer for 10 minutes.", "", 600)]
    [InlineData("set a ten-minute timer", "", 600)]
    [InlineData("Please start a pasta timer for twenty five minutes", "pasta", 1500)]
    [InlineData("set a timer for an hour and a half", "", 5400)]
    [InlineData("set a timer for half an hour", "", 1800)]
    [InlineData("set a timer for two and a half hours for the roast", "roast", 9000)]
    [InlineData("create a timer for 1 hour and 30 minutes called laundry", "laundry", 5400)]
    [InlineData("create a timer called laundry for 1 hour 5 minutes", "laundry", 3900)]
    [InlineData("timer 90 seconds", "", 90)]
    [InlineData("5 minute timer", "", 300)]
    [InlineData("a 5 minute timer", "", 300)]
    [InlineData("set a 10 minute timer to check the oven", "check the oven", 600)]
    [InlineData("set a timer for one hundred and twenty minutes", "", 7200)]
    public void Parses_set(string text, string name, int seconds)
    {
        var c = TimerCommand.Parse(text);
        Assert.Equal(new TimerCommand(TimerAction.Set, name, TimeSpan.FromSeconds(seconds)), c);
    }

    [Theory]
    [InlineData("stop the timer", TimerAction.Stop, "", false)]
    [InlineData("Cancel all timers", TimerAction.Stop, "", true)]
    [InlineData("cancel the timers", TimerAction.Stop, "", true)]
    [InlineData("stop the ten minute timer", TimerAction.Stop, "10 minute", false)]
    [InlineData("pause the pasta timer", TimerAction.Pause, "pasta", false)]
    [InlineData("resume timer", TimerAction.Resume, "", false)]
    [InlineData("How much time is left?", TimerAction.Query, "", false)]
    [InlineData("how long is left on the pasta timer", TimerAction.Query, "pasta", false)]
    [InlineData("how much time is left on all timers", TimerAction.Query, "", false)]
    [InlineData("what's the timer status", TimerAction.Query, "", false)]
    [InlineData("time remaining", TimerAction.Query, "", false)]
    public void Parses_control(string text, TimerAction action, string name, bool all)
    {
        var c = TimerCommand.Parse(text);
        Assert.Equal(new TimerCommand(action, name, All: all), c);
    }

    [Theory]
    [InlineData("buy a timer for the oven")]
    [InlineData("return the 5 minute timer to the store")]
    [InlineData("set up the sprinkler timer")]
    [InlineData("remind me in 10 minutes")]
    [InlineData("how much does a car cost")]
    [InlineData("how long is the Golden Gate bridge")]
    [InlineData("what's the status")]
    [InlineData("stop the newspaper")]
    [InlineData("")]
    [InlineData(null)]
    public void Ignores_everything_else(string? text) => Assert.Null(TimerCommand.Parse(text));

    [Fact]
    public void Unrelated_time_left_question_is_not_claimed()
    {
        using var timers = Create();
        Assert.Null(timers.TryHandle("how much time is left until Christmas"));
    }

    [Fact]
    public void Snapshot_lists_the_soonest_first_and_freezes_paused_ones()
    {
        using var timers = Create();
        timers.TryHandle("set a roast timer for 2 hours");
        timers.TryHandle("set a pasta timer for 20 minutes");
        timers.TryHandle("pause the pasta timer");
        Advance(timers, 60);
        Assert.Equal(new[]
        {
            new TimerStatus("pasta", "Pasta timer", 1_200_000, 1_200_000, true),
            new TimerStatus("roast", "Roast timer", 7_200_000, 7_140_000, false),
        }, timers.Snapshot());
    }

    [Fact]
    public void Page_controls_touch_only_the_exact_timer_and_say_nothing()
    {
        using var timers = Create();
        Assert.True(timers.Create(" Pasta Sauce timer! ", TimeSpan.FromMinutes(20)));
        Assert.True(timers.Create("", TimeSpan.FromMinutes(10)));
        Assert.False(timers.Create("long", TimeSpan.FromDays(8)));
        Assert.Equal(new[] { "10 minute", "pasta sauce" }, timers.Snapshot().Select(t => t.Id));

        Assert.False(timers.Control("pasta", TimerAction.Stop));   // spoken, this would match "pasta sauce"
        Assert.True(timers.Control("pasta sauce", TimerAction.Pause));
        Assert.True(timers.Snapshot()[1].Paused);
        Assert.True(timers.Control("pasta sauce", TimerAction.Stop));
        Assert.Equal("10 minute", Assert.Single(timers.Snapshot()).Id);
        Assert.False(_said.TryTake(out _, 200));
    }

    [Fact]
    public void Announces_half_quarter_and_done_once_each()
    {
        using var timers = Create();
        timers.TryHandle("set a pasta timer for 20 minutes");
        Assert.Equal("Pasta timer set for 20 minutes", Said());

        Advance(timers, 599);
        Advance(timers, 1.5);
        Assert.Equal("10 minutes left on the pasta timer", Said());
        Advance(timers, 1);
        Advance(timers, 299);
        Assert.Equal("5 minutes left on the pasta timer", Said());
        Advance(timers, 300);
        Assert.Equal("Pasta timer is done", Said());
        Advance(timers, 60);
        Assert.False(_said.TryTake(out _, 100));
    }

    [Fact]
    public void Pausing_holds_the_time_left()
    {
        using var timers = Create();
        timers.TryHandle("set a timer for 10 minutes");
        Advance(timers, 60);
        Assert.Equal("10 minute timer paused with 9 minutes left", timers.TryHandle("pause the timer"));
        Advance(timers, 3600);
        Assert.Equal("9 minutes left on the 10 minute timer, paused", timers.TryHandle("how much time is left"));
        Assert.Equal("10 minute timer resumed with 9 minutes left", timers.TryHandle("resume the timer"));
        Advance(timers, 30);
        Assert.Equal("8 minutes 30 seconds left on the 10 minute timer", timers.TryHandle("how much time is left"));
        Assert.Equal("10 minute timer stopped with 8 minutes 30 seconds left", timers.TryHandle("stop the timer"));
        Assert.Equal("No timers are running", timers.TryHandle("how much time is left"));
    }

    [Fact]
    public void Several_timers_need_a_name_or_all()
    {
        using var timers = Create();
        timers.TryHandle("set a timer for 10 minutes");
        timers.TryHandle("set a pasta timer for 5 minutes");
        timers.TryHandle("set a pasta timer for 8 minutes");

        Assert.Equal("Which timer? There are 3: 10 minute, pasta, pasta 2", timers.TryHandle("stop the timer"));
        Assert.Equal("Pasta timer 2 stopped with 8 minutes left", timers.TryHandle("stop pasta timer 2"));
        Assert.Equal("There is no egg timer", timers.TryHandle("stop the egg timer"));
        Assert.Equal("5 minutes left on the pasta timer. 10 minutes left on the 10 minute timer", timers.TryHandle("how much time is left"));
        timers.TryHandle("stop all timers");
        Assert.Equal("No timers are running", timers.TryHandle("how much time is left"));
    }

    [Fact]
    public void Timers_survive_a_restart()
    {
        using (var first = Create())
        {
            first.TryHandle("set a pasta timer for 20 minutes");
            Said();
        }
        using var second = Create();
        Advance(second, 600);
        Assert.Equal("10 minutes left on the pasta timer", Said());

        using var third = Create();
        Advance(third, 1500);
        Assert.Equal("Pasta timer finished 15 minutes ago", Said());
    }

    [Fact]
    public void Short_timers_skip_announcements_too_close_to_the_end()
    {
        using var timers = Create();
        timers.TryHandle("set a timer for 30 seconds");
        Said();
        Advance(timers, 15);
        Assert.Equal("15 seconds left on the 30 second timer", Said());
        Advance(timers, 8);
        Assert.False(_said.TryTake(out _, 100));
        Advance(timers, 7);
        Assert.Equal("30 second timer is done", Said());
    }
}
