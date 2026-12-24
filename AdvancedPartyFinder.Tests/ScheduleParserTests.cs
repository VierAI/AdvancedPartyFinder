using AdvancedPartyFinder.Core.Models;
using AdvancedPartyFinder.Core.Parsing;

namespace AdvancedPartyFinder.Tests;

public sealed class ScheduleParserTests
{
    private static readonly TimeZoneInfo EasternFixed =
        TimeZoneInfo.CreateCustomTimeZone("EST", TimeSpan.FromHours(-5), "Eastern Standard Time", "Eastern Standard Time");

    private static readonly TimeZoneInfo PacificFixed =
        TimeZoneInfo.CreateCustomTimeZone("PST", TimeSpan.FromHours(-8), "Pacific Standard Time", "Pacific Standard Time");

    // Friday Dec 18, 2026 3:30 PM EST (20:30 UTC)
    private static readonly DateTimeOffset FriAfternoonUtc = new(2026, 12, 18, 20, 30, 0, TimeSpan.Zero);

    [Fact]
    public void ParsesDateAndCrossMidnightShortMeridiemWithEt()
    {
        const string ad = "Eorzean Starlight Festival 12/19 2p-2a ET! DJs, Gamba, Santa & More! eorzeanstarlightfestival.carrd.co";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(sched);
        TestAssert.True(sched!.HasTimezone);
        TestAssert.True(sched.ParsedFromDate);

        var etDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("Dec 19 2p-2a", etDisplay.ShortText);
        TestAssert.Equal(ScheduleStatus.Future, etDisplay.Status);

        var ptDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, PacificFixed, use24Hour: false);
        TestAssert.Equal("Dec 19 11a-11p", ptDisplay.ShortText);

        var pt24 = sched.FormatForLocalDisplay(FriAfternoonUtc, PacificFixed, use24Hour: true);
        TestAssert.Equal("Dec 19 11:00-23:00", pt24.ShortText);
    }

    [Fact]
    public void ParsesBareHoursWithEnDashAndPtAndIgnoresHousingSlash()
    {
        const string ad = "★☆★ Club Eclipse TINSEL 7–10 PT | Live DJs | Ice Rink, 10M DRT | Zalera Goblet 13/35 | clubeclipse.carrd.co ★☆★";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(sched);
        TestAssert.True(sched!.HasTimezone);
        TestAssert.False(sched.ParsedFromDate);

        // 7-10 PT = 7pm-10pm PST = 10pm-1am EST
        var ptDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, PacificFixed, use24Hour: false);
        TestAssert.Equal("7p-10p", ptDisplay.ShortText);
        TestAssert.Equal(ScheduleStatus.TodayUpcoming, ptDisplay.Status);

        var etDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("10p-1a", etDisplay.ShortText);
    }

    [Fact]
    public void ParsesMultiDayDateRangeAndShowsOpenNowWhenInsideActiveWindow()
    {
        const string ad = "A Winter RP Festival 12/17-12/19 • 4-10 PM EST Mat • LB • W6 • P33 the-florette.com";
        // Friday Dec 18 at 6:00 PM EST (23:00 UTC) -> inside 12/17-12/19 AND inside 4-10 PM EST!
        var activeNowUtc = new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero);
        var sched = ScheduleParser.Parse(ad, activeNowUtc);
        TestAssert.NotNull(sched);

        var etOpen = sched!.FormatForLocalDisplay(activeNowUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("NOW - 10p", etOpen.ShortText);
        TestAssert.Equal(ScheduleStatus.OpenNow, etOpen.Status);

        var ptOpen = sched.FormatForLocalDisplay(activeNowUtc, PacificFixed, use24Hour: false);
        TestAssert.Equal("NOW - 7p", ptOpen.ShortText);
        TestAssert.Equal(ScheduleStatus.OpenNow, ptOpen.Status);

        // Before the festival starts (Dec 16)
        var beforeUtc = new DateTimeOffset(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);
        var schedBefore = ScheduleParser.Parse(ad, beforeUtc);
        var etBefore = schedBefore!.FormatForLocalDisplay(beforeUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("Dec 17-19 4p-10p", etBefore.ShortText);
    }

    [Fact]
    public void ParsesStandaloneDayOfWeekOnly()
    {
        const string ad = "Starlight Raffle 750k Prizes + Gift | HE MPRESS | MON | Dyn Raff Empy W5 P30 | 18+ RP | the-empress.crd.co";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(sched);
        TestAssert.Equal(DayOfWeek.Monday, sched!.DayOfWeekOnly);

        var display = sched.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("Mon", display.ShortText);
        TestAssert.Equal(ScheduleStatus.Future, display.Status);
    }

    [Fact]
    public void ParsesMonthOrdinalAndTightTimezoneWithoutSpace()
    {
        const string ad = "★STARLIGHT FESTIVAL★DEC 20th★7p-12aEST★Raf-Gob-W17-Plts 32-43★Details at starlight2026.carrd.co/";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(sched);
        TestAssert.True(sched!.HasTimezone);
        TestAssert.True(sched.ParsedFromDate);

        var etDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("Dec 20 7p-12a", etDisplay.ShortText);

        var ptDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, PacificFixed, use24Hour: false);
        TestAssert.Equal("Dec 20 4p-9p", ptDisplay.ShortText);
    }

    [Fact]
    public void ParsesDayOfWeekAndBareCrossMidnightRange()
    {
        const string ad = "SAT 10-2 EST | Seraph-Mist-W27-P1 | PHOTOBOOTH | 10M Bingo | BJ | SCRATCHERS | GPOSE Contest";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(sched);
        TestAssert.True(sched!.HasTimezone);
        TestAssert.True(sched.ParsedFromDayOfWeek);

        var etDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("Sat 10p-2a", etDisplay.ShortText);

        var ptDisplay = sched.FormatForLocalDisplay(FriAfternoonUtc, PacificFixed, use24Hour: false);
        TestAssert.Equal("Sat 7p-11p", ptDisplay.ShortText);
    }

    [Fact]
    public void ParsesDayFirstDateAndShowsOpenNowDuringEvening()
    {
        const string ad = "[RP] ' Starlight Collab 18 Dec 9pm-2am EST Goblin - Lav Beds - W7 P6 Bards, Dancers, Games!";
        var schedAfternoon = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.NotNull(schedAfternoon);

        var etAfternoon = schedAfternoon!.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("9p-2a", etAfternoon.ShortText);
        TestAssert.Equal(ScheduleStatus.TodayUpcoming, etAfternoon.Status);

        // 10:30 PM EST on Dec 18 (03:30 UTC Dec 19) -> currently open!
        var friNightUtc = new DateTimeOffset(2026, 12, 19, 3, 30, 0, TimeSpan.Zero);
        var schedNight = ScheduleParser.Parse(ad, friNightUtc);
        var etNight = schedNight!.FormatForLocalDisplay(friNightUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("NOW - 2a", etNight.ShortText);
        TestAssert.Equal(ScheduleStatus.OpenNow, etNight.Status);

        var etNight24 = schedNight.FormatForLocalDisplay(friNightUtc, EasternFixed, use24Hour: true);
        TestAssert.Equal("NOW - 02:00", etNight24.ShortText);
    }

    [Fact]
    public void ParsesOpenNowUntilAndTwentyFourSeven()
    {
        const string openUntilAd = "★ SUPERNOVA CAFE ★ OPEN NOW - 12pm EST Levi->LB->W16->Lily Hills Rm43";
        var morningUtc = new DateTimeOffset(2026, 12, 18, 14, 0, 0, TimeSpan.Zero); // 9am EST
        var sched = ScheduleParser.Parse(openUntilAd, morningUtc);
        TestAssert.NotNull(sched);
        var etDisplay = sched!.FormatForLocalDisplay(morningUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("NOW - 12p", etDisplay.ShortText);
        TestAssert.Equal(ScheduleStatus.OpenNow, etDisplay.Status);

        const string twentyFourSevenAd = "[21+ RP] 24/7 N/SFW Indigo Cove Hanging Spot! Primal-Behemoth-Mist-W2-P20";
        var sched24 = ScheduleParser.Parse(twentyFourSevenAd, FriAfternoonUtc);
        TestAssert.NotNull(sched24);
        var disp24 = sched24!.FormatForLocalDisplay(FriAfternoonUtc, EasternFixed, use24Hour: false);
        TestAssert.Equal("24/7", disp24.ShortText);
        TestAssert.Equal(ScheduleStatus.OpenNow, disp24.Status);
    }

    [Fact]
    public void DoesNotMistakeHousingSlashDateOrRandomSunWordForSchedule()
    {
        const string ad = "Midnight Sun Lounge | Cozy Vibes | Zalera Goblet 12/25";
        var sched = ScheduleParser.Parse(ad, FriAfternoonUtc);
        TestAssert.Null(sched);
    }
}
