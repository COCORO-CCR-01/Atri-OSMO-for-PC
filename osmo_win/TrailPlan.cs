namespace OsmoWin;

internal readonly record struct TrailPlan(long DurationSeconds, long Count)
{
    public double IntervalSeconds => DurationSeconds / (Count - 1.0);
    public double Due(long index) => DurationSeconds * (index / (Count - 1.0));

    public double Position(long slot)
    {
        long leg = Count - 1;
        long offset = slot % leg;
        return ((slot / leg & 1) == 0 ? offset : leg - offset) / (double)leg;
    }

    public static double OutputSeconds(double captureSeconds, int multiplier, int fps) =>
        System.Math.Max(1.0 / fps, captureSeconds / multiplier);

    public static bool TryCreate(int minutes, int interval, out TrailPlan plan)
    {
        plan = default;
        long seconds = minutes * 60L;
        if (minutes < 1 || interval < 3 || interval > seconds) return false;
        // Spread the intermediate slots evenly, keeping both end points and never shortening the requested interval.
        plan = new TrailPlan(seconds, seconds / interval + 1);
        return true;
    }
}
