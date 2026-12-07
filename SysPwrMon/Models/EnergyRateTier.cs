namespace SysPwrMon.Models;

/// One time-of-day rate tier for energy cost calculation: the half-open
/// local wall-clock interval [StartHour, EndHour) in decimal hours (0-24).
/// When EndHour < StartHour the tier wraps midnight (e.g. 21:00-08:00
/// overnight); one 00:00-24:00 tier is the flat whole-day rate.
///
/// Why a record: tiers are pure data that is serialized to JSON for
/// persistence and compared by value — a record gives all three for
/// free, and the JSON round trip works against the positional ctor.
public sealed record EnergyRateTier(double StartHour, double EndHour, double PricePerKwh)
{
    /// <summary>
    /// True when a local wall-clock hour (decimal) falls inside this tier.
    /// 24:00 normalizes to the end of the day (24) or the start of it (0),
    /// so both 00:00-24:00 and 24:00-00:00 select the entire day.
    /// </summary>
    public bool ContainsHour(double hour)
    {
        double start = StartHour == 24 ? 0 : StartHour;
        double end = EndHour == 24 ? 24 : EndHour;
        // Plain comparisons: C# range patterns (`is >= x and < y`) require
        // constant bounds, and the tier edges are runtime values.
        return end > start
            ? hour >= start && hour < end
            : hour >= start || hour < end; // wraps past midnight
    }
}
