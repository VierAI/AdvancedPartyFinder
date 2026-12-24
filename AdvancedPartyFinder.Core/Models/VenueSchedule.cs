using System.Globalization;

namespace AdvancedPartyFinder.Core.Models;

public enum ScheduleStatus
{
    Unknown = 0,
    OpenNow = 1,
    TodayUpcoming = 2,
    Future = 3,
    Unzoned = 4,
}

public sealed record ScheduleDisplayInfo(
    string ShortText,
    string TooltipText,
    ScheduleStatus Status);

/// <summary>
/// Structured event schedule parsed from a venue's PF description.
/// Stores resolved UTC instants when a timezone is known so the UI can
/// render local times (LT) dynamically in 12-hour or 24-hour format.
/// </summary>
public sealed record VenueSchedule
{
    public required string RawText { get; init; }
    public bool Is24x7 { get; init; }
    public bool IsExplicitOpenNow { get; init; }
    public bool HasTimezone { get; init; }
    public bool ParsedFromDate { get; init; }
    public bool ParsedFromDayOfWeek { get; init; }
    public string? SourceTimeZoneLabel { get; init; }

    public DateTimeOffset? StartUtc { get; init; }
    public DateTimeOffset? EndUtc { get; init; }

    public DateOnly? RangeStartDate { get; init; }
    public DateOnly? RangeEndDate { get; init; }
    public DayOfWeek? DayOfWeekOnly { get; init; }

    /// <summary>
    /// Fallback display string when a time range had no recognizable timezone.
    /// </summary>
    public string? UnzonedText { get; init; }

    /// <summary>
    /// Richness score used when picking the best schedule across multiple shouters of the same venue.
    /// </summary>
    public int RichnessScore
    {
        get
        {
            var score = 0;
            if (Is24x7) score += 30;
            if (StartUtc.HasValue && EndUtc.HasValue) score += 100;
            else if (EndUtc.HasValue) score += 80;
            else if (StartUtc.HasValue) score += 60;
            if (HasTimezone) score += 25;
            if (RangeStartDate.HasValue && RangeEndDate.HasValue) score += 15;
            if (ParsedFromDate || ParsedFromDayOfWeek) score += 10;
            if (IsExplicitOpenNow) score += 20;
            if (DayOfWeekOnly.HasValue) score += 15;
            if (!string.IsNullOrEmpty(UnzonedText)) score += 10;
            return score;
        }
    }

    public bool IsOpenNow(DateTimeOffset nowUtc)
    {
        if (Is24x7)
            return true;

        if (StartUtc.HasValue && EndUtc.HasValue)
            return nowUtc >= StartUtc.Value && nowUtc < EndUtc.Value;

        if (IsExplicitOpenNow)
        {
            if (EndUtc.HasValue)
                return nowUtc < EndUtc.Value;
            return true;
        }

        return false;
    }

    public int GetSortRank(DateTimeOffset nowUtc)
    {
        if (IsOpenNow(nowUtc))
            return 0;
        if (StartUtc.HasValue && StartUtc.Value >= nowUtc)
            return 1;
        if (!string.IsNullOrEmpty(UnzonedText) || DayOfWeekOnly.HasValue)
            return 2;
        return 3;
    }

    public ScheduleDisplayInfo FormatForLocalDisplay(
        DateTimeOffset nowUtc,
        TimeZoneInfo? localTimeZone = null,
        bool use24Hour = false)
    {
        var tz = localTimeZone ?? TimeZoneInfo.Local;
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var tzShort = GetLocalTimeZoneShortName(tz, nowLocal);

        if (Is24x7)
        {
            return new ScheduleDisplayInfo(
                "24/7",
                $"Open 24/7\nAd: {RawText}",
                ScheduleStatus.OpenNow);
        }

        // Active window with resolved end time (either Start..End or Explicit NOW..End)
        if (EndUtc.HasValue && IsOpenNow(nowUtc))
        {
            var endLocal = TimeZoneInfo.ConvertTime(EndUtc.Value, tz);
            var endCompact = FormatClock(endLocal, use24Hour);
            var endFull = FormatClockFull(endLocal, use24Hour);
            var remaining = EndUtc.Value - nowUtc;
            var remText = FormatDuration(remaining);

            var tooltip = StartUtc.HasValue
                ? $"Open now ({remText} left)\nLocal: {FormatDateShort(TimeZoneInfo.ConvertTime(StartUtc.Value, tz))} {FormatClockFull(TimeZoneInfo.ConvertTime(StartUtc.Value, tz), use24Hour)} - {endFull} {tzShort}\nAd: {RawText}"
                : $"Open now ({remText} left)\nLocal: Open now until {endFull} {tzShort}\nAd: {RawText}";

            return new ScheduleDisplayInfo($"NOW - {endCompact}", tooltip, ScheduleStatus.OpenNow);
        }

        // Full resolved start + end range
        if (StartUtc.HasValue && EndUtc.HasValue)
        {
            var startLocal = TimeZoneInfo.ConvertTime(StartUtc.Value, tz);
            var endLocal = TimeZoneInfo.ConvertTime(EndUtc.Value, tz);
            var startDate = DateOnly.FromDateTime(startLocal.DateTime);
            var todayLocal = DateOnly.FromDateTime(nowLocal.DateTime);

            var rangeClock = $"{FormatClock(startLocal, use24Hour)}-{FormatClock(endLocal, use24Hour)}";
            var fullLocal = $"{startLocal:ddd MMM d}, {FormatClockFull(startLocal, use24Hour)} - {FormatClockFull(endLocal, use24Hour)} {tzShort}";

            string shortText;
            ScheduleStatus status;

            if (RangeStartDate.HasValue && RangeEndDate.HasValue && todayLocal < RangeStartDate.Value)
            {
                var datePrefix = FormatDateRangePrefix(RangeStartDate.Value, RangeEndDate.Value);
                shortText = $"{datePrefix} {rangeClock}";
                status = ScheduleStatus.Future;
            }
            else if (startDate == todayLocal)
            {
                shortText = rangeClock;
                status = ScheduleStatus.TodayUpcoming;
            }
            else if (ParsedFromDayOfWeek && !ParsedFromDate)
            {
                shortText = $"{startLocal:ddd} {rangeClock}";
                status = ScheduleStatus.Future;
            }
            else
            {
                shortText = $"{FormatDateShort(startLocal)} {rangeClock}";
                status = ScheduleStatus.Future;
            }

            var statusLine = StartUtc.Value > nowUtc
                ? $"Starts in {FormatDuration(StartUtc.Value - nowUtc)}"
                : "Event window passed";

            var tooltip = $"{statusLine}\nLocal: {fullLocal}\nAd: {RawText}";
            return new ScheduleDisplayInfo(shortText, tooltip, status);
        }

        // Single resolved start time (e.g., "12/19 @ 7P EST" or "8:00pm EST")
        if (StartUtc.HasValue)
        {
            var startLocal = TimeZoneInfo.ConvertTime(StartUtc.Value, tz);
            var startDate = DateOnly.FromDateTime(startLocal.DateTime);
            var todayLocal = DateOnly.FromDateTime(nowLocal.DateTime);

            if (IsExplicitOpenNow)
            {
                var fullLocal = $"{startLocal:ddd MMM d}, {FormatClockFull(startLocal, use24Hour)} {tzShort}";
                return new ScheduleDisplayInfo(
                    "NOW",
                    $"Open now\nLocal start: {fullLocal}\nAd: {RawText}",
                    ScheduleStatus.OpenNow);
            }

            var clock = FormatClock(startLocal, use24Hour);
            string shortText;
            ScheduleStatus status;
            if (startDate == todayLocal)
            {
                shortText = clock;
                status = ScheduleStatus.TodayUpcoming;
            }
            else if (ParsedFromDayOfWeek && !ParsedFromDate)
            {
                shortText = $"{startLocal:ddd} {clock}";
                status = ScheduleStatus.Future;
            }
            else
            {
                shortText = $"{FormatDateShort(startLocal)} {clock}";
                status = ScheduleStatus.Future;
            }

            var fullLine = $"{startLocal:ddd MMM d}, {FormatClockFull(startLocal, use24Hour)} {tzShort}";
            var statusLine = StartUtc.Value > nowUtc
                ? $"Starts in {FormatDuration(StartUtc.Value - nowUtc)}"
                : "Started";
            return new ScheduleDisplayInfo(shortText, $"{statusLine}\nLocal: {fullLine}\nAd: {RawText}", status);
        }

        // Explicit NOW without end time
        if (IsExplicitOpenNow)
        {
            return new ScheduleDisplayInfo(
                "NOW",
                $"Open now\nAd: {RawText}",
                ScheduleStatus.OpenNow);
        }

        // Day-of-week only (e.g., "| MON |")
        if (DayOfWeekOnly.HasValue)
        {
            var shortDay = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedDayName(DayOfWeekOnly.Value);
            var fullDay = CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(DayOfWeekOnly.Value);
            return new ScheduleDisplayInfo(
                shortDay,
                $"Scheduled day: {fullDay}\nAd: {RawText}",
                ScheduleStatus.Future);
        }

        // Unzoned time range (no timezone given in ad)
        if (!string.IsNullOrWhiteSpace(UnzonedText))
        {
            return new ScheduleDisplayInfo(
                UnzonedText,
                $"Timezone not specified in ad\nAd: {RawText}",
                ScheduleStatus.Unzoned);
        }

        return new ScheduleDisplayInfo("--", string.Empty, ScheduleStatus.Unknown);
    }

    private static string FormatClock(DateTimeOffset dt, bool use24Hour)
    {
        if (use24Hour)
            return dt.ToString("HH:mm", CultureInfo.InvariantCulture);

        var hour12 = dt.Hour % 12;
        if (hour12 == 0) hour12 = 12;
        var suffix = dt.Hour < 12 ? "a" : "p";
        return dt.Minute == 0
            ? $"{hour12}{suffix}"
            : $"{hour12}:{dt.Minute:00}{suffix}";
    }

    private static string FormatClockFull(DateTimeOffset dt, bool use24Hour) =>
        use24Hour
            ? dt.ToString("HH:mm", CultureInfo.InvariantCulture)
            : dt.ToString("h:mm tt", CultureInfo.InvariantCulture);

    private static string FormatDateShort(DateTimeOffset dt) =>
        dt.ToString("MMM d", CultureInfo.InvariantCulture);

    private static string FormatDateRangePrefix(DateOnly start, DateOnly end)
    {
        if (start.Month == end.Month)
            return $"{start.ToString("MMM", CultureInfo.InvariantCulture)} {start.Day}-{end.Day}";
        return $"{start.ToString("MMM d", CultureInfo.InvariantCulture)}-{end.ToString("MMM d", CultureInfo.InvariantCulture)}";
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalMinutes < 1)
            return "<1m";
        if (ts.TotalHours < 1)
            return $"{(int)Math.Ceiling(ts.TotalMinutes)}m";
        if (ts.TotalDays < 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes}m";
        return $"{(int)ts.TotalDays}d {ts.Hours}h";
    }

    private static string GetLocalTimeZoneShortName(TimeZoneInfo tz, DateTimeOffset localTime)
    {
        var name = tz.IsDaylightSavingTime(localTime) ? tz.DaylightName : tz.StandardName;
        if (string.IsNullOrWhiteSpace(name))
            return "LT";

        // Build clean abbreviation from multi-word Windows/IANA names (e.g. "Eastern Standard Time" -> "EST")
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && parts.All(p => char.IsLetter(p[0])))
        {
            Span<char> abbr = stackalloc char[Math.Min(parts.Length, 5)];
            for (var i = 0; i < abbr.Length; i++)
                abbr[i] = char.ToUpperInvariant(parts[i][0]);
            return new string(abbr);
        }

        return name.Length <= 6 ? name : "LT";
    }
}
