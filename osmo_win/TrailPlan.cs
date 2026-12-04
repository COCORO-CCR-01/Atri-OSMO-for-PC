namespace OsmoWin;

internal readonly record struct TrailPlan(int DurationSeconds, int Count)
{
    public double IntervalSeconds => DurationSeconds / (Count - 1.0);
    public double Due(int index) => (double)DurationSeconds * index / (Count - 1);

    public static bool TryCreate(int minutes, int interval, out TrailPlan plan)
    {
        plan = default;
        if (minutes is < 1 or > 480 || interval is < 3 or > 3600 || interval > minutes * 60) return false;
        int seconds = minutes * 60;
        // Spread the intermediate slots evenly, keeping both end points and never shortening the requested interval.
        plan = new TrailPlan(seconds, seconds / interval + 1);
        return true;
    }
}
