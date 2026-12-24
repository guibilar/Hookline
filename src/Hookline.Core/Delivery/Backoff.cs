namespace Hookline.Core.Delivery;

public static class Backoff
{
    /// <summary>
    /// The delay after failed attempt number <paramref name="attempt"/> (1 or more): it doubles up to the maximum.
    /// The jitter takes away up to half, so that deliveries that failed together do not all come back together.
    /// </summary>
    public static TimeSpan Delay(int attempt, TimeSpan first, TimeSpan max, double jitter)
    {
        var full = Math.Min(first.TotalSeconds * Math.Pow(2, attempt - 1), max.TotalSeconds);
        return TimeSpan.FromSeconds(full * (1 - jitter / 2));
    }
}
