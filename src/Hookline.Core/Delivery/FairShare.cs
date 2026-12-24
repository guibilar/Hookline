namespace Hookline.Core.Delivery;

/// <summary>
/// Divides the places of a worker between tenants. A tenant can hold as many places as stay free, so one tenant gets
/// half of the worker, two get a third each, and there is room for a tenant that sends its first event.
/// </summary>
public static class FairShare
{
    /// <summary>A tenant that is at its limit even if no other tenant has work.</summary>
    public static bool IsFull(int free, int running) => running > 0 && (free + running) / 2 <= running;

    /// <summary>How many more deliveries each tenant can start now. A tenant without a place always gets one.</summary>
    public static Dictionary<Guid, int> Divide(int free, IReadOnlyDictionary<Guid, int> running, IEnumerable<Guid> tenants)
    {
        var result = tenants.Distinct().ToDictionary(t => t, t => running.GetValueOrDefault(t) == 0 ? 1 : 0);
        var open = result.Keys.ToList();
        while (open.Count > 0)
        {
            var limit = (free + open.Sum(t => running.GetValueOrDefault(t))) / (open.Count + 1);
            // A tenant above the limit gives no places back now, so the others share without it.
            if (open.RemoveAll(t => running.GetValueOrDefault(t) >= limit) > 0) continue;
            foreach (var t in open) result[t] = limit - running.GetValueOrDefault(t);
            break;
        }
        return result;
    }
}
