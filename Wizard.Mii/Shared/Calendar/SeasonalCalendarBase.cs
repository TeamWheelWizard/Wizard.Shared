namespace WheelWizard.Shared.Calendar;

public interface ISeasonalCalendar
{
    bool IsAprilFirst { get; }

    /// <summary>All of December, whether or not the user wants the decorations.</summary>
    bool IsChristmasSeason { get; }

    /// <summary>Miis wear Santa hats and the app is decorated: it's December and the user hasn't turned that off.</summary>
    bool IsChristmas { get; }
}

public abstract class SeasonalCalendarBase(TimeProvider timeProvider) : ISeasonalCalendar
{
    private static readonly TimeZoneInfo LondonTimeZone = GetLondonTimeZone();

    public bool IsAprilFirst
    {
        get
        {
            var now = timeProvider.GetUtcNow();
            var localNow = TimeZoneInfo.ConvertTime(now, timeProvider.LocalTimeZone);
            if (localNow.Month == 4 && localNow.Day == 1)
                return true;

            var londonNow = TimeZoneInfo.ConvertTime(now, LondonTimeZone);
            return londonNow.Month == 4 && londonNow.Day == 1;
        }
    }

    public bool IsChristmas => IsChristmasSeason && DecorationsEnabled;

    public bool IsChristmasSeason => TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), timeProvider.LocalTimeZone).Month == 12;

    /// <summary>Whether the user wants the seasonal decorations.</summary>
    protected abstract bool DecorationsEnabled { get; }

    private static TimeZoneInfo GetLondonTimeZone()
    {
        foreach (var timeZoneId in new[] { "Europe/London", "GMT Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }

        return TimeZoneInfo.Utc;
    }
}
