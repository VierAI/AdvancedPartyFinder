using System.Globalization;
using System.Text.RegularExpressions;
using AdvancedPartyFinder.Core.Models;

namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>
/// Parses venue open/close schedules, dates, days of week, NOW/24-7 indicators,
/// and timezones from normalized Party Finder text.
/// </summary>
public static class ScheduleParser
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private const string TzGroup =
        @"(?<tz>EASTERN|CENTRAL|MOUNTAIN|PACIFIC|EST|EDT|ET|PST|PDT|PT|CST|CDT|CT|MST|MDT|MT|UTC|GMT|ST|WET|WEST|CEST|CET|BST|MEZ|MESZ|HEC|HNEC|HAEC|JST|AWST|ACST|ACDT|AEDT|AEST|AET|NZST|NZDT|NZT)";

    private const string Sep = @"(?:\s*[-–—−~]+\s*|\s+(?:to|until|til)\s+)";

    private static readonly Regex TwentyFourSevenRegex = new(
        @"(?<![0-9])24\s*/\s*7(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex OpenNowUntilRegex = new(
        @"\b(?:open\s+now|now\s+open|open|now)\s*(?:[-–—−~]+|\b(?:to|until|til)\b)\s*" +
        @"(?<eh>\d{1,2})(?::(?<em>\d{2}))?\s*(?<ea>am|pm|a|p)?(?:\s*" + TzGroup + @")?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex ExplicitOpenNowRegex = new(
        @"\b(?:open\s+now|now\s+open)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Time range where at least one side has am/pm/a/p OR colon (e.g., 2p-2a ET, 7p-12aEST, 4-10 PM EST, 9pm-2am EST, 20:00-02:00 UTC)
    private static readonly Regex MeridiemOrColonRangeRegex = new(
        @"(?<![a-z0-9:/])(?<sh>\d{1,2})(?::(?<sm>\d{2}))?\s*(?<sa>am|pm|a|p)?" +
        Sep +
        @"(?<eh>\d{1,2})(?::(?<em>\d{2}))?\s*(?<ea>am|pm|a|p)?" +
        @"(?:\s*" + TzGroup + @")?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Bare hour range with mandatory timezone (e.g., "7–10 PT", "10-2 EST")
    private static readonly Regex BareRangeWithTzRegex = new(
        @"(?<![a-z0-9:/])(?<sh>\d{1,2})" +
        Sep +
        @"(?<eh>\d{1,2})\s+" + TzGroup + @"(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Single start time with timezone (e.g., "7P EST", "8:00pm EST", "@ 10pm EST")
    private static readonly Regex SingleTimeWithTzRegex = new(
        @"(?:@\s*)?(?<![a-z0-9:/])(?<sh>\d{1,2})(?::(?<sm>\d{2}))?\s*(?<sa>am|pm|a|p)\s*" + TzGroup + @"(?![a-z0-9])|" +
        @"(?:@\s*)?(?<![a-z0-9:/])(?<sh2>\d{1,2}):(?<sm2>\d{2})\s+" + TzGroup + @"(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Numeric date range: 12/17-12/19 or 12/17 - 12/19
    private static readonly Regex NumericDateRangeRegex = new(
        @"(?<![a-z0-9/])(?<m1>\d{1,2})/(?<d1>\d{1,2})\s*[-–—−~]+\s*(?<m2>\d{1,2})/(?<d2>\d{1,2})(?![0-9/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Numeric single date: 12/19
    private static readonly Regex NumericSingleDateRegex = new(
        @"(?<![a-z0-9/])(?<m>\d{1,2})/(?<d>\d{1,2})(?![0-9/])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private const string MonthNames =
        @"jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?";

    // Month-first date: DEC 20th, Dec 17-19
    private static readonly Regex MonthFirstDateRegex = new(
        @"(?<![a-z0-9])(?<mon>" + MonthNames + @")\.?\s+(?<d1>\d{1,2})(?:st|nd|rd|th)?(?:\s*[-–—−~]+\s*(?<d2>\d{1,2})(?:st|nd|rd|th)?)?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Day-first date: 18 Dec, 18th Dec
    private static readonly Regex DayFirstDateRegex = new(
        @"(?<![a-z0-9])(?<d>\d{1,2})(?:st|nd|rd|th)?\s+(?<mon>" + MonthNames + @")\.?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Full, plural, or abbreviated day of week
    private static readonly Regex DayOfWeekRegex = new(
        @"(?<![a-z0-9])(?<dow>mondays?|tuesdays?|wednesdays?|thursdays?|fridays?|saturdays?|sundays?|mon|tue|tues|wed|thu|thur|thurs|fri|sat|sun)(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    // Preceding housing district guard so "Goblet 12/25" or "Lavebeds 12/25" is never parsed as a date
    private static readonly Regex PrecedingHousingTokenRegex = new(
        @"\b(?:mists?|gob(?:le(?:ts?)?|s)?|(?:lav(?:e(?:n(?:d(?:e(?:r)?)?)?)?)?|lavan(?:d(?:e(?:r)?)?)?)(?:\s*beds?)?|beds?|lbeds?|lbs?|shir(?:o(?:g(?:a(?:n(?:e)?)?)?)?)?|emp(?:y(?:r(?:e(?:u(?:m)?|a(?:n)?)?|i(?:u(?:m)?)?)?)?)?|ward|w|plot|p)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Dictionary<string, int> MonthMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["january"] = 1,
        ["feb"] = 2, ["february"] = 2,
        ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4,
        ["may"] = 5,
        ["jun"] = 6, ["june"] = 6,
        ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8,
        ["sep"] = 9, ["sept"] = 9, ["september"] = 9,
        ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11,
        ["dec"] = 12, ["december"] = 12,
    };

    private static readonly Dictionary<string, DayOfWeek> DayOfWeekMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sun"] = DayOfWeek.Sunday, ["sunday"] = DayOfWeek.Sunday, ["sundays"] = DayOfWeek.Sunday,
        ["mon"] = DayOfWeek.Monday, ["monday"] = DayOfWeek.Monday, ["mondays"] = DayOfWeek.Monday,
        ["tue"] = DayOfWeek.Tuesday, ["tues"] = DayOfWeek.Tuesday, ["tuesday"] = DayOfWeek.Tuesday, ["tuesdays"] = DayOfWeek.Tuesday,
        ["wed"] = DayOfWeek.Wednesday, ["wednesday"] = DayOfWeek.Wednesday, ["wednesdays"] = DayOfWeek.Wednesday,
        ["thu"] = DayOfWeek.Thursday, ["thur"] = DayOfWeek.Thursday, ["thurs"] = DayOfWeek.Thursday, ["thursday"] = DayOfWeek.Thursday, ["thursdays"] = DayOfWeek.Thursday,
        ["fri"] = DayOfWeek.Friday, ["friday"] = DayOfWeek.Friday, ["fridays"] = DayOfWeek.Friday,
        ["sat"] = DayOfWeek.Saturday, ["saturday"] = DayOfWeek.Saturday, ["saturdays"] = DayOfWeek.Saturday,
    };

    private static readonly Dictionary<string, TimeSpan> FixedTzOffsets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EST"] = TimeSpan.FromHours(-5),
        ["EDT"] = TimeSpan.FromHours(-4),
        ["CST"] = TimeSpan.FromHours(-6),
        ["CDT"] = TimeSpan.FromHours(-5),
        ["MST"] = TimeSpan.FromHours(-7),
        ["MDT"] = TimeSpan.FromHours(-6),
        ["PST"] = TimeSpan.FromHours(-8),
        ["PDT"] = TimeSpan.FromHours(-7),
        ["ST"] = TimeSpan.Zero,
        ["UTC"] = TimeSpan.Zero,
        ["GMT"] = TimeSpan.Zero,
        ["WET"] = TimeSpan.Zero,
        ["WEST"] = TimeSpan.FromHours(1),
        ["BST"] = TimeSpan.FromHours(1),
        ["CET"] = TimeSpan.FromHours(1),
        ["MEZ"] = TimeSpan.FromHours(1),
        ["HEC"] = TimeSpan.FromHours(1),
        ["HNEC"] = TimeSpan.FromHours(1),
        ["CEST"] = TimeSpan.FromHours(2),
        ["MESZ"] = TimeSpan.FromHours(2),
        ["HAEC"] = TimeSpan.FromHours(2),
        ["AWST"] = TimeSpan.FromHours(8),
        ["JST"] = TimeSpan.FromHours(9),
        ["ACST"] = TimeSpan.FromMinutes(9 * 60 + 30),
        ["ACDT"] = TimeSpan.FromMinutes(10 * 60 + 30),
        ["AEST"] = TimeSpan.FromHours(10),
        ["AEDT"] = TimeSpan.FromHours(11),
        ["NZST"] = TimeSpan.FromHours(12),
        ["NZDT"] = TimeSpan.FromHours(13),
    };

    private static readonly Dictionary<string, (string Iana, string Windows, TimeSpan FallbackStd)> DynamicTzZones =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ET"] = ("America/New_York", "Eastern Standard Time", TimeSpan.FromHours(-5)),
            ["EASTERN"] = ("America/New_York", "Eastern Standard Time", TimeSpan.FromHours(-5)),
            ["CT"] = ("America/Chicago", "Central Standard Time", TimeSpan.FromHours(-6)),
            ["CENTRAL"] = ("America/Chicago", "Central Standard Time", TimeSpan.FromHours(-6)),
            ["MT"] = ("America/Denver", "Mountain Standard Time", TimeSpan.FromHours(-7)),
            ["MOUNTAIN"] = ("America/Denver", "Mountain Standard Time", TimeSpan.FromHours(-7)),
            ["PT"] = ("America/Los_Angeles", "Pacific Standard Time", TimeSpan.FromHours(-8)),
            ["PACIFIC"] = ("America/Los_Angeles", "Pacific Standard Time", TimeSpan.FromHours(-8)),
            ["AET"] = ("Australia/Sydney", "AUS Eastern Standard Time", TimeSpan.FromHours(10)),
            ["NZT"] = ("Pacific/Auckland", "New Zealand Standard Time", TimeSpan.FromHours(12)),
        };

    private static string NormalizeTzLabel(string tz) => tz.ToUpperInvariant() switch
    {
        "EASTERN" => "ET",
        "CENTRAL" => "CT",
        "MOUNTAIN" => "MT",
        "PACIFIC" => "PT",
        var upper => upper,
    };

    // French/German/Japanese hour ranges (e.g. "21h-00h ST", "21h30-01h00 CET", "20-23 Uhr MEZ", "21時~24時", "21時半〜24時")
    private static readonly Regex LocalizedHourRangeRegex = new(
        @"(?<![a-z0-9:/])(?<sh>\d{1,2})(?:h(?<sm>\d{2})?|(?<jhalf>時半)|時)\s*[-–—−~〜～]+\s*(?<eh>\d{1,2})(?:h(?<em>\d{2})?|(?<ejhalf>時半)|時)?(?:\s*Uhr)?(?:\s*" + TzGroup + @")?(?![a-z0-9])|" +
        @"(?<![a-z0-9:/])(?<sh2>\d{1,2})\s*[-–—−~〜～]+\s*(?<eh2>\d{1,2})\s*Uhr(?:\s*" + TzGroup + @")?(?![a-z0-9])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    public static VenueSchedule? Parse(string normalizedText, DateTimeOffset? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(normalizedText))
            return null;

        var nowUtc = utcNow ?? DateTimeOffset.UtcNow;

        try
        {
            // 1. 24/7 always wins cleanly
            if (TwentyFourSevenRegex.IsMatch(normalizedText))
            {
                return new VenueSchedule
                {
                    RawText = "24/7",
                    Is24x7 = true,
                    IsExplicitOpenNow = true,
                    HasTimezone = true,
                };
            }

            var explicitOpenNow = ExplicitOpenNowRegex.IsMatch(normalizedText);

            // 2. "OPEN NOW - 12pm EST" / "NOW - 2am EST"
            var openUntilMatch = OpenNowUntilRegex.Match(normalizedText);
            if (openUntilMatch.Success &&
                TryParseClockPart(
                    openUntilMatch.Groups["eh"].Value,
                    openUntilMatch.Groups["em"].Value,
                    openUntilMatch.Groups["ea"].Value,
                    out var untilHour,
                    out var untilMin,
                    out var untilHasMeridiem,
                    out var untilHasColon))
            {
                var tzLabel = openUntilMatch.Groups["tz"].Value.Trim();
                if (untilHasMeridiem || untilHasColon || !string.IsNullOrEmpty(tzLabel))
                {
                    if (!untilHasMeridiem && untilHour >= 1 && untilHour <= 11 && !untilHasColon)
                        untilHour = untilHour <= 5 ? untilHour : untilHour + 12;

                    if (!string.IsNullOrEmpty(tzLabel))
                    {
                        var endUtc = ResolveUpcomingEndUtc(nowUtc, untilHour, untilMin, tzLabel);
                        return new VenueSchedule
                        {
                            RawText = openUntilMatch.Value.Trim(),
                            IsExplicitOpenNow = true,
                            HasTimezone = true,
                            SourceTimeZoneLabel = NormalizeTzLabel(tzLabel),
                            StartUtc = null,
                            EndUtc = endUtc,
                        };
                    }

                    return new VenueSchedule
                    {
                        RawText = openUntilMatch.Value.Trim(),
                        IsExplicitOpenNow = true,
                        HasTimezone = false,
                        UnzonedText = $"NOW - {FormatUnzonedClock(untilHour, untilMin)}",
                    };
                }
            }

            // 3. Extract optional date / date range / day of week
            var dateInfo = ExtractDateInfo(normalizedText, nowUtc);

            // 4. Try time range (meridiem/colon first, then bare range with TZ)
            if (TryExtractTimeRange(normalizedText, out var range))
            {
                var rawSnippet = BuildRawSnippet(dateInfo?.RawText, range.RawText);
                if (!string.IsNullOrEmpty(range.TzLabel))
                {
                    var (startUtc, endUtc, rangeStartDate, rangeEndDate) = ResolveRangeToUtc(
                        nowUtc,
                        range.StartHour,
                        range.StartMin,
                        range.EndHour,
                        range.EndMin,
                        range.TzLabel,
                        dateInfo);

                    return new VenueSchedule
                    {
                        RawText = rawSnippet,
                        IsExplicitOpenNow = explicitOpenNow,
                        HasTimezone = true,
                        ParsedFromDate = dateInfo is { HasExplicitDate: true },
                        ParsedFromDayOfWeek = dateInfo is { DayOfWeek: not null },
                        SourceTimeZoneLabel = NormalizeTzLabel(range.TzLabel),
                        StartUtc = startUtc,
                        EndUtc = endUtc,
                        RangeStartDate = rangeStartDate,
                        RangeEndDate = rangeEndDate,
                    };
                }

                // Time range found, but no timezone in ad
                var unzonedRange = $"{FormatUnzonedClock(range.StartHour, range.StartMin)}-{FormatUnzonedClock(range.EndHour, range.EndMin)}";
                return new VenueSchedule
                {
                    RawText = rawSnippet,
                    IsExplicitOpenNow = explicitOpenNow,
                    HasTimezone = false,
                    UnzonedText = explicitOpenNow ? $"NOW - {FormatUnzonedClock(range.EndHour, range.EndMin)}" : unzonedRange,
                };
            }

            // 5. Single start time with TZ (e.g. "12/19 @ 7P EST", "8:00pm EST")
            var singleMatch = SingleTimeWithTzRegex.Match(normalizedText);
            if (singleMatch.Success)
            {
                var shStr = singleMatch.Groups["sh"].Success ? singleMatch.Groups["sh"].Value : singleMatch.Groups["sh2"].Value;
                var smStr = singleMatch.Groups["sm"].Success ? singleMatch.Groups["sm"].Value : singleMatch.Groups["sm2"].Value;
                var saStr = singleMatch.Groups["sa"].Value;
                var tzLabel = singleMatch.Groups["tz"].Value.Trim();

                if (TryParseClockPart(shStr, smStr, saStr, out var sHour, out var sMin, out _, out _))
                {
                    var (startUtc, _, rangeStartDate, rangeEndDate) = ResolveRangeToUtc(
                        nowUtc,
                        sHour,
                        sMin,
                        null,
                        null,
                        tzLabel,
                        dateInfo);

                    return new VenueSchedule
                    {
                        RawText = BuildRawSnippet(dateInfo?.RawText, singleMatch.Value.Trim()),
                        IsExplicitOpenNow = explicitOpenNow,
                        HasTimezone = true,
                        ParsedFromDate = dateInfo is { HasExplicitDate: true },
                        ParsedFromDayOfWeek = dateInfo is { DayOfWeek: not null },
                        SourceTimeZoneLabel = tzLabel.ToUpperInvariant(),
                        StartUtc = startUtc,
                        RangeStartDate = rangeStartDate,
                        RangeEndDate = rangeEndDate,
                    };
                }
            }

            // 6. Explicit OPEN NOW without any time range
            if (explicitOpenNow)
            {
                return new VenueSchedule
                {
                    RawText = "OPEN NOW",
                    IsExplicitOpenNow = true,
                    HasTimezone = false,
                };
            }

            // 7. Standalone day-of-week (e.g. "| MON |")
            if (dateInfo is { DayOfWeek: not null, IsSafeStandaloneDow: true })
            {
                return new VenueSchedule
                {
                    RawText = dateInfo.RawText,
                    ParsedFromDayOfWeek = true,
                    DayOfWeekOnly = dateInfo.DayOfWeek,
                };
            }

            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private sealed record DateParseInfo(
        string RawText,
        bool HasExplicitDate,
        int? StartMonth,
        int? StartDay,
        int? EndMonth,
        int? EndDay,
        DayOfWeek? DayOfWeek,
        bool IsSafeStandaloneDow);

    private sealed record TimeRangeParse(
        string RawText,
        int StartHour,
        int StartMin,
        int EndHour,
        int EndMin,
        string? TzLabel);

    private static DateParseInfo? ExtractDateInfo(string text, DateTimeOffset nowUtc)
    {
        // 1. Numeric date range: 12/17-12/19
        foreach (Match m in NumericDateRangeRegex.Matches(text))
        {
            if (IsPrecededByHousingToken(text, m.Index))
                continue;

            if (TryParseMonthDay(m.Groups["m1"].Value, m.Groups["d1"].Value, out var m1, out var d1) &&
                TryParseMonthDay(m.Groups["m2"].Value, m.Groups["d2"].Value, out var m2, out var d2))
            {
                return new DateParseInfo(m.Value.Trim(), true, m1, d1, m2, d2, null, false);
            }
        }

        // 2. Month-first date: DEC 20th, Dec 17-19
        var mf = MonthFirstDateRegex.Match(text);
        if (mf.Success && MonthMap.TryGetValue(mf.Groups["mon"].Value, out var mfMonth) &&
            int.TryParse(mf.Groups["d1"].Value, out var mfDay1) && mfDay1 is >= 1 and <= 31)
        {
            int? mfDay2 = null;
            if (mf.Groups["d2"].Success && int.TryParse(mf.Groups["d2"].Value, out var d2Val) && d2Val is >= 1 and <= 31)
                mfDay2 = d2Val;

            return new DateParseInfo(
                mf.Value.Trim(),
                true,
                mfMonth,
                mfDay1,
                mfDay2.HasValue ? mfMonth : null,
                mfDay2,
                null,
                false);
        }

        // 3. Day-first date: 18 Dec
        var df = DayFirstDateRegex.Match(text);
        if (df.Success && MonthMap.TryGetValue(df.Groups["mon"].Value, out var dfMonth) &&
            int.TryParse(df.Groups["d"].Value, out var dfDay) && dfDay is >= 1 and <= 31)
        {
            return new DateParseInfo(df.Value.Trim(), true, dfMonth, dfDay, null, null, null, false);
        }

        // 4. Numeric single date: 12/19 (guarded against housing ward/plot like "Goblet 12/25")
        foreach (Match m in NumericSingleDateRegex.Matches(text))
        {
            if (IsPrecededByHousingToken(text, m.Index))
                continue;

            if (TryParseMonthDay(m.Groups["m"].Value, m.Groups["d"].Value, out var mon, out var day))
                return new DateParseInfo(m.Value.Trim(), true, mon, day, null, null, null, false);
        }

        // 5. Day of week (including multi-day lists like "Wed/Thur/Friday" -> pick today or soonest upcoming day)
        DateParseInfo? bestDow = null;
        var bestOffset = int.MaxValue;
        var todayDow = DateTimeOffset.UtcNow.DayOfWeek;
        foreach (Match m in DayOfWeekRegex.Matches(text))
        {
            var token = m.Groups["dow"].Value;
            if (!DayOfWeekMap.TryGetValue(token, out var dow))
                continue;

            var isFullWord = token.Length >= 6;
            var isDelimiterBounded = IsStandaloneDayToken(text, m.Index, m.Length);

            // For ambiguous 3-letter words like "sun" (e.g. "Midnight Sun"), require delimiter bounding or full word
            if (!isFullWord && !isDelimiterBounded && string.Equals(token, "sun", StringComparison.OrdinalIgnoreCase))
                continue;

            var dayOffset = ((int)dow - (int)todayDow + 7) % 7;
            if (dayOffset < bestOffset)
            {
                bestOffset = dayOffset;
                bestDow = new DateParseInfo(m.Value.Trim(), false, null, null, null, null, dow, isFullWord || isDelimiterBounded);
            }
        }

        if (bestDow is not null)
            return bestDow;

        return null;
    }

    private static bool TryExtractTimeRange(string text, out TimeRangeParse result)
    {
        result = null!;

        // Pass 1: ranges with at least one meridiem (a/p/am/pm) or colon (HH:MM)
        foreach (Match m in MeridiemOrColonRangeRegex.Matches(text))
        {
            var shStr = m.Groups["sh"].Value;
            var smStr = m.Groups["sm"].Value;
            var saStr = m.Groups["sa"].Value;
            var ehStr = m.Groups["eh"].Value;
            var emStr = m.Groups["em"].Value;
            var eaStr = m.Groups["ea"].Value;
            var tzStr = m.Groups["tz"].Value.Trim();

            var hasMeridiem = !string.IsNullOrEmpty(saStr) || !string.IsNullOrEmpty(eaStr);
            var hasColon = !string.IsNullOrEmpty(smStr) || !string.IsNullOrEmpty(emStr);

            if (!hasMeridiem && !hasColon)
                continue;

            // Reject numeric ranges like "12-19" with neither meridiem nor colon
            if (!int.TryParse(shStr, out var shRaw) || !int.TryParse(ehStr, out var ehRaw))
                continue;

            var sm = string.IsNullOrEmpty(smStr) ? 0 : int.Parse(smStr, CultureInfo.InvariantCulture);
            var em = string.IsNullOrEmpty(emStr) ? 0 : int.Parse(emStr, CultureInfo.InvariantCulture);
            if (sm is < 0 or > 59 || em is < 0 or > 59)
                continue;

            if (!ResolveRangeHours(shRaw, saStr, ehRaw, eaStr, hasColon, out var startHour, out var endHour))
                continue;

            result = new TimeRangeParse(
                m.Value.Trim(),
                startHour,
                sm,
                endHour,
                em,
                string.IsNullOrEmpty(tzStr) ? null : tzStr);
            return true;
        }

        // Pass 2: bare hour range with explicit TZ (e.g., "7–10 PT", "10-2 EST")
        foreach (Match m in BareRangeWithTzRegex.Matches(text))
        {
            if (!int.TryParse(m.Groups["sh"].Value, out var shRaw) ||
                !int.TryParse(m.Groups["eh"].Value, out var ehRaw))
                continue;

            var tzStr = m.Groups["tz"].Value.Trim();
            if (!ResolveBareRangeHours(shRaw, ehRaw, out var startHour, out var endHour))
                continue;

            result = new TimeRangeParse(m.Value.Trim(), startHour, 0, endHour, 0, tzStr);
            return true;
        }

        // Pass 3: French/German/Japanese hour ranges ("21h-00h ST", "20-23 Uhr MEZ", "21時~24時", "21時半~24時")
        foreach (Match m in LocalizedHourRangeRegex.Matches(text))
        {
            var shStr = m.Groups["sh"].Success ? m.Groups["sh"].Value : m.Groups["sh2"].Value;
            var ehStr = m.Groups["eh"].Success ? m.Groups["eh"].Value : m.Groups["eh2"].Value;
            if (!int.TryParse(shStr, out var shRaw) || !int.TryParse(ehStr, out var ehRaw))
                continue;

            if (shRaw is < 0 or > 24 || ehRaw is < 0 or > 24)
                continue;

            var sm = m.Groups["jhalf"].Success
                ? 30
                : (m.Groups["sm"].Success ? int.Parse(m.Groups["sm"].Value, CultureInfo.InvariantCulture) : 0);
            var em = m.Groups["ejhalf"].Success
                ? 30
                : (m.Groups["em"].Success ? int.Parse(m.Groups["em"].Value, CultureInfo.InvariantCulture) : 0);

            if (sm is < 0 or > 59 || em is < 0 or > 59)
                continue;

            var sHour = shRaw == 24 ? 0 : shRaw;
            var eHour = ehRaw == 24 ? 0 : ehRaw;
            var tzStr = m.Groups["tz"].Value.Trim();
            if (string.IsNullOrEmpty(tzStr) && ContainsJapaneseScript(text))
                tzStr = "JST";

            result = new TimeRangeParse(
                m.Value.Trim(),
                sHour,
                sm,
                eHour,
                em,
                string.IsNullOrEmpty(tzStr) ? null : tzStr);
            return true;
        }

        return false;
    }

    private static bool ContainsJapaneseScript(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if ((c >= 0x3040 && c <= 0x30FF) || (c >= 0x4E00 && c <= 0x9FFF))
                return true;
        }

        return false;
    }

    private static bool ResolveRangeHours(
        int shRaw,
        string sa,
        int ehRaw,
        string ea,
        bool hasColon,
        out int startHour,
        out int endHour)
    {
        startHour = 0;
        endHour = 0;

        var startHasMeridiem = !string.IsNullOrEmpty(sa);
        var endHasMeridiem = !string.IsNullOrEmpty(ea);

        if (startHasMeridiem && endHasMeridiem)
        {
            if (!TryApplyMeridiem(shRaw, sa, out startHour) || !TryApplyMeridiem(ehRaw, ea, out endHour))
                return false;
            return true;
        }

        if (startHasMeridiem && !endHasMeridiem)
        {
            if (!TryApplyMeridiem(shRaw, sa, out startHour))
                return false;
            if (ehRaw is < 1 or > 12)
            {
                if (ehRaw is >= 0 and <= 23 && hasColon)
                {
                    endHour = ehRaw;
                    return true;
                }
                return false;
            }

            // Infer end meridiem from start: e.g. "10pm-2" -> 2am, "4pm-10" -> 10pm
            var startIsPm = IsPm(sa);
            var endIsPm = ehRaw > (shRaw % 12) ? startIsPm : !startIsPm;
            endHour = ApplyMeridiemUnchecked(ehRaw, endIsPm);
            return true;
        }

        if (!startHasMeridiem && endHasMeridiem)
        {
            if (!TryApplyMeridiem(ehRaw, ea, out endHour))
                return false;
            if (shRaw is < 1 or > 12)
                return false;

            // Infer start meridiem from end:
            // "4-10 PM" -> 4pm-10pm; "2-6am" -> 2am-6am; "10-2 AM" -> 10pm-2am; "10-12 PM" -> 10am-12pm
            var endIsPm = IsPm(ea);
            var startIsPm = (shRaw < ehRaw && ehRaw != 12) ? endIsPm : !endIsPm;
            startHour = ApplyMeridiemUnchecked(shRaw, startIsPm);
            return true;
        }

        // Neither has meridiem, must be 24h colon format (e.g., 20:00-02:00)
        if (hasColon && shRaw is >= 0 and <= 23 && ehRaw is >= 0 and <= 23)
        {
            startHour = shRaw;
            endHour = ehRaw;
            return true;
        }

        return false;
    }

    private static bool ResolveBareRangeHours(int shRaw, int ehRaw, out int startHour, out int endHour)
    {
        startHour = 0;
        endHour = 0;

        if (shRaw is < 0 or > 23 || ehRaw is < 0 or > 23 || shRaw == ehRaw)
            return false;

        // 24-hour style (e.g., 20-02 or 14-18)
        if (shRaw > 12 || ehRaw > 12 || shRaw == 0 || ehRaw == 0)
        {
            startHour = shRaw;
            endHour = ehRaw;
            return true;
        }

        // 12-hour evening/night venue heuristic:
        // "7–10 PT" -> 7pm-10pm (19-22)
        // "10-2 EST" -> 10pm-2am (22-02)
        // "12-4 EST" -> 12pm-4pm (12-16)
        if (shRaw == 12)
        {
            startHour = 12;
            endHour = ehRaw == 12 ? 0 : ehRaw + 12;
            return true;
        }

        if (shRaw < ehRaw)
        {
            startHour = shRaw + 12;
            endHour = ehRaw == 12 ? 0 : ehRaw + 12;
            return true;
        }

        // shRaw > ehRaw (e.g., 10-2 -> 10pm-2am)
        startHour = shRaw + 12;
        endHour = ehRaw == 12 ? 0 : ehRaw;
        return true;
    }

    private static (DateTimeOffset StartUtc, DateTimeOffset? EndUtc, DateOnly? RangeStart, DateOnly? RangeEnd)
        ResolveRangeToUtc(
            DateTimeOffset nowUtc,
            int startHour,
            int startMin,
            int? endHour,
            int? endMin,
            string tzLabel,
            DateParseInfo? dateInfo)
    {
        var nowOffset = ResolveTimeZoneOffset(tzLabel, nowUtc);
        var nowInSource = nowUtc.ToOffset(nowOffset);
        var todayInSource = DateOnly.FromDateTime(nowInSource.DateTime);

        var crossesMidnight = endHour.HasValue &&
                              (endHour.Value < startHour || (endHour.Value == startHour && (endMin ?? 0) <= startMin));

        DateOnly anchorDate;
        DateOnly? rangeStart = null;
        DateOnly? rangeEnd = null;

        if (dateInfo is { HasExplicitDate: true, StartMonth: not null, StartDay: not null })
        {
            var startDate = ResolveClosestDate(todayInSource, dateInfo.StartMonth.Value, dateInfo.StartDay.Value);

            if (dateInfo.EndMonth.HasValue && dateInfo.EndDay.HasValue)
            {
                var endDate = ResolveDateOnOrAfter(startDate, dateInfo.EndMonth.Value, dateInfo.EndDay.Value);
                rangeStart = startDate;
                rangeEnd = endDate;

                // If today (or yesterday's post-midnight tail) falls inside the multi-day range, anchor to that active day!
                var yesterday = todayInSource.AddDays(-1);
                if (crossesMidnight &&
                    yesterday >= startDate && yesterday <= endDate &&
                    IsWithinWindow(nowUtc, yesterday, startHour, startMin, endHour!.Value, endMin ?? 0, tzLabel))
                {
                    anchorDate = yesterday;
                }
                else if (todayInSource >= startDate && todayInSource <= endDate)
                {
                    anchorDate = todayInSource;
                }
                else
                {
                    anchorDate = startDate;
                }
            }
            else
            {
                anchorDate = startDate;
            }
        }
        else if (dateInfo is { DayOfWeek: not null })
        {
            var targetDow = dateInfo.DayOfWeek.Value;
            var yesterday = todayInSource.AddDays(-1);

            if (crossesMidnight &&
                yesterday.DayOfWeek == targetDow &&
                IsWithinWindow(nowUtc, yesterday, startHour, startMin, endHour!.Value, endMin ?? 0, tzLabel))
            {
                anchorDate = yesterday;
            }
            else if (todayInSource.DayOfWeek == targetDow)
            {
                anchorDate = todayInSource;
            }
            else
            {
                var daysAhead = ((int)targetDow - (int)todayInSource.DayOfWeek + 7) % 7;
                if (daysAhead == 0) daysAhead = 7;
                anchorDate = todayInSource.AddDays(daysAhead);
            }
        }
        else
        {
            // No date/day in ad: check yesterday's cross-midnight tail first, otherwise today
            var yesterday = todayInSource.AddDays(-1);
            if (crossesMidnight &&
                IsWithinWindow(nowUtc, yesterday, startHour, startMin, endHour!.Value, endMin ?? 0, tzLabel))
            {
                anchorDate = yesterday;
            }
            else
            {
                anchorDate = todayInSource;
            }
        }

        var startUtc = BuildUtcInstant(anchorDate, startHour, startMin, tzLabel);
        DateTimeOffset? endUtc = null;
        if (endHour.HasValue)
        {
            var endDate = crossesMidnight ? anchorDate.AddDays(1) : anchorDate;
            endUtc = BuildUtcInstant(endDate, endHour.Value, endMin ?? 0, tzLabel);
        }

        return (startUtc, endUtc, rangeStart, rangeEnd);
    }

    private static DateTimeOffset ResolveUpcomingEndUtc(DateTimeOffset nowUtc, int endHour, int endMin, string tzLabel)
    {
        var nowOffset = ResolveTimeZoneOffset(tzLabel, nowUtc);
        var nowInSource = nowUtc.ToOffset(nowOffset);
        var today = DateOnly.FromDateTime(nowInSource.DateTime);

        var candidate = BuildUtcInstant(today, endHour, endMin, tzLabel);
        if (candidate <= nowUtc)
            candidate = BuildUtcInstant(today.AddDays(1), endHour, endMin, tzLabel);

        return candidate;
    }

    private static bool IsWithinWindow(
        DateTimeOffset nowUtc,
        DateOnly anchorDate,
        int startHour,
        int startMin,
        int endHour,
        int endMin,
        string tzLabel)
    {
        var start = BuildUtcInstant(anchorDate, startHour, startMin, tzLabel);
        var crossesMidnight = endHour < startHour || (endHour == startHour && endMin <= startMin);
        var end = BuildUtcInstant(crossesMidnight ? anchorDate.AddDays(1) : anchorDate, endHour, endMin, tzLabel);
        return nowUtc >= start && nowUtc < end;
    }

    private static DateTimeOffset BuildUtcInstant(DateOnly date, int hour, int minute, string tzLabel)
    {
        var localUnspecified = new DateTime(date.Year, date.Month, date.Day, hour, minute, 0, DateTimeKind.Unspecified);

        if (FixedTzOffsets.TryGetValue(tzLabel, out var fixedOffset))
            return new DateTimeOffset(localUnspecified, fixedOffset).ToUniversalTime();

        if (DynamicTzZones.TryGetValue(tzLabel, out var dyn))
        {
            var tz = TryFindTimeZone(dyn.Iana) ?? TryFindTimeZone(dyn.Windows);
            if (tz is not null)
            {
                var offset = tz.GetUtcOffset(localUnspecified);
                return new DateTimeOffset(localUnspecified, offset).ToUniversalTime();
            }

            return new DateTimeOffset(localUnspecified, dyn.FallbackStd).ToUniversalTime();
        }

        return new DateTimeOffset(localUnspecified, TimeSpan.Zero);
    }

    private static TimeSpan ResolveTimeZoneOffset(string tzLabel, DateTimeOffset referenceUtc)
    {
        if (FixedTzOffsets.TryGetValue(tzLabel, out var fixedOffset))
            return fixedOffset;

        if (DynamicTzZones.TryGetValue(tzLabel, out var dyn))
        {
            var tz = TryFindTimeZone(dyn.Iana) ?? TryFindTimeZone(dyn.Windows);
            if (tz is not null)
                return tz.GetUtcOffset(referenceUtc);
            return dyn.FallbackStd;
        }

        return TimeSpan.Zero;
    }

    private static TimeZoneInfo? TryFindTimeZone(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch
        {
            return null;
        }
    }

    private static DateOnly ResolveClosestDate(DateOnly today, int month, int day)
    {
        var candidates = new List<DateOnly>(3);
        foreach (var yr in new[] { today.Year - 1, today.Year, today.Year + 1 })
        {
            if (day <= DateTime.DaysInMonth(yr, month))
                candidates.Add(new DateOnly(yr, month, day));
        }

        if (candidates.Count == 0)
            return today;

        // Prefer dates within [-7, +300] days of today
        foreach (var c in candidates)
        {
            var diff = c.DayNumber - today.DayNumber;
            if (diff is >= -7 and <= 300)
                return c;
        }

        return candidates.OrderBy(c => Math.Abs(c.DayNumber - today.DayNumber)).First();
    }

    private static DateOnly ResolveDateOnOrAfter(DateOnly start, int month, int day)
    {
        for (var yr = start.Year; yr <= start.Year + 1; yr++)
        {
            if (day <= DateTime.DaysInMonth(yr, month))
            {
                var d = new DateOnly(yr, month, day);
                if (d >= start)
                    return d;
            }
        }

        return start;
    }

    private static bool TryParseMonthDay(string monthStr, string dayStr, out int month, out int day)
    {
        month = 0;
        day = 0;
        if (!int.TryParse(monthStr, out month) || !int.TryParse(dayStr, out day))
            return false;
        return month is >= 1 and <= 12 && day is >= 1 and <= 31;
    }

    private static bool TryParseClockPart(
        string hourStr,
        string minStr,
        string meridiem,
        out int hour,
        out int min,
        out bool hasMeridiem,
        out bool hasColon)
    {
        hour = 0;
        min = 0;
        hasMeridiem = !string.IsNullOrEmpty(meridiem);
        hasColon = !string.IsNullOrEmpty(minStr);

        if (!int.TryParse(hourStr, out var rawH))
            return false;

        if (hasColon)
        {
            if (!int.TryParse(minStr, out min) || min is < 0 or > 59)
                return false;
        }

        if (hasMeridiem)
            return TryApplyMeridiem(rawH, meridiem, out hour);

        if (rawH is < 0 or > 23)
            return false;

        hour = rawH;
        return true;
    }

    private static bool TryApplyMeridiem(int rawHour, string meridiem, out int hour24)
    {
        hour24 = 0;
        if (rawHour is < 1 or > 12)
            return false;

        hour24 = ApplyMeridiemUnchecked(rawHour, IsPm(meridiem));
        return true;
    }

    private static int ApplyMeridiemUnchecked(int rawHour, bool isPm) =>
        isPm ? (rawHour == 12 ? 12 : rawHour + 12) : (rawHour == 12 ? 0 : rawHour);

    private static bool IsPm(string meridiem) =>
        meridiem.StartsWith('p') || meridiem.StartsWith('P');

    private static bool IsPrecededByHousingToken(string text, int index)
    {
        if (index <= 0)
            return false;

        var start = Math.Max(0, index - 24);
        var slice = text[start..index];
        return PrecedingHousingTokenRegex.IsMatch(slice);
    }

    private static bool IsStandaloneDayToken(string text, int index, int length)
    {
        var beforeOk = index == 0;
        if (!beforeOk)
        {
            var i = index - 1;
            while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
            beforeOk = i < 0 || !char.IsLetterOrDigit(text[i]);
        }

        var afterIdx = index + length;
        var afterOk = afterIdx >= text.Length;
        if (!afterOk)
        {
            var j = afterIdx;
            while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
            afterOk = j >= text.Length || !char.IsLetter(text[j]);
        }

        return beforeOk && afterOk;
    }

    private static string BuildRawSnippet(string? dateRaw, string timeRaw) =>
        string.IsNullOrWhiteSpace(dateRaw) ? timeRaw : $"{dateRaw} {timeRaw}";

    private static string FormatUnzonedClock(int hour24, int min)
    {
        var h12 = hour24 % 12;
        if (h12 == 0) h12 = 12;
        var suffix = hour24 < 12 ? "a" : "p";
        return min == 0 ? $"{h12}{suffix}" : $"{h12}:{min:00}{suffix}";
    }
}
