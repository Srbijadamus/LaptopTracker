namespace LaptopTracker.Helpers;

// Lease/DaaS end state derived from LeaseEndDatePlanned. None = no end date set.
public enum LeaseStatus { None, Expired, EndsSoon, Valid }

public static class DateTimeHelper
{
    // How far ahead a lease end still counts as "ends soon".
    public const int LeaseEndsSoonDays = 90;

    // Query-string / cookie values for the Lease/DaaS End filter dropdown.
    public const string LeaseFilterExpired  = "expired";
    public const string LeaseFilterEndsSoon = "endssoon";
    public const string LeaseFilterValid    = "valid";
    public const string LeaseFilterNotSet   = "notset";

    private static readonly TimeZoneInfo _cet =
        TimeZoneInfo.FindSystemTimeZoneById("Central Europe Standard Time");

    public static DateTime ToCet(this DateTime utcDt)
    {
        var dt = DateTime.SpecifyKind(utcDt, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(dt, _cet);
    }

    // Lease/DaaS end date is edited as a date only. Legacy rows may carry a time
    // component, so a save that leaves the date untouched must not silently drop it:
    // keep the stored value when the date is unchanged, otherwise take the new date
    // (time 00:00:00). Cleared input means NULL.
    public static DateTime? MergeEditedDate(DateTime? stored, DateTime? posted)
    {
        if (posted is null) return null;
        if (stored is not null && stored.Value.Date == posted.Value.Date) return stored;
        return posted.Value.Date;
    }

    // Single source of truth for the lease state, compared on the date part only against
    // the server's local today (the same clock DateTime.Today gives the rest of the app).
    // NULL -> None ("not set"); before today -> Expired; today..today+90 -> EndsSoon;
    // later than today+90 -> Valid.
    public static LeaseStatus ClassifyLease(DateTime? leaseEnd) =>
        ClassifyLease(leaseEnd, DateTime.Today);

    public static LeaseStatus ClassifyLease(DateTime? leaseEnd, DateTime today)
    {
        if (leaseEnd is null) return LeaseStatus.None;

        var end = leaseEnd.Value.Date;
        var reference = today.Date;

        if (end < reference) return LeaseStatus.Expired;
        return end <= reference.AddDays(LeaseEndsSoonDays) ? LeaseStatus.EndsSoon : LeaseStatus.Valid;
    }

    // True when a lease end falls into the selected bucket; empty/null/"All" matches everything.
    public static bool MatchesLeaseFilter(DateTime? leaseEnd, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return true;
        return ClassifyLease(leaseEnd) switch
        {
            LeaseStatus.Expired  => filter == LeaseFilterExpired,
            LeaseStatus.EndsSoon => filter == LeaseFilterEndsSoon,
            LeaseStatus.Valid    => filter == LeaseFilterValid,
            _                    => filter == LeaseFilterNotSet
        };
    }

    // Stable sort by lease end; rows without an end date always sort last.
    public static IOrderedEnumerable<T> OrderByLeaseEnd<T>(
        IEnumerable<T> source, Func<T, DateTime?> selector, string? leaseSort)
    {
        var first = source.OrderBy(x => selector(x) == null);
        return leaseSort == "desc" ? first.ThenByDescending(selector) : first.ThenBy(selector);
    }
}

// Per-bucket counts for the Lease/DaaS End filter dropdown, computed from a list of
// lease-end dates (one per visible row) with the other active filters already applied.
public class LeaseCounts
{
    public int All { get; set; }
    public int Expired { get; set; }
    public int EndsSoon { get; set; }
    public int Valid { get; set; }
    public int NotSet { get; set; }

    public static LeaseCounts Compute(IEnumerable<DateTime?> leaseEnds, DateTime? today = null)
    {
        var c = new LeaseCounts();
        var reference = today ?? DateTime.Today;
        foreach (var end in leaseEnds)
        {
            c.All++;
            switch (DateTimeHelper.ClassifyLease(end, reference))
            {
                case LeaseStatus.Expired:  c.Expired++;  break;
                case LeaseStatus.EndsSoon: c.EndsSoon++; break;
                case LeaseStatus.Valid:    c.Valid++;    break;
                default:                   c.NotSet++;   break;
            }
        }
        return c;
    }
}
