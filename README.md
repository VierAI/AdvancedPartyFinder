# Advanced Party Finder

A Dalamud (API 15 / .NET 10) plugin for **Final Fantasy XIV** that makes browsing, searching, filtering, and traveling to Party Finder venues effortless—especially after the cross-DC Party Finder merge.

## Features
- **Background & Multi-Page PF Capture:** Passively captures every listing via `IPartyFinderGui.ReceiveListing`, plus an on-demand **Scan PF** button (and optional auto-scan when opened) that silently sweeps pages (with a safe server cooldown) without forcing the native Party Finder window onto your screen.
- **"Adv PF" Native Button:** Injects a native **Adv PF** pill button next to the bottom-right Refresh button on the native Party Finder window to toggle the venue browser in one click.
- **Boxed / Stylized Glyph Decoding:** Converts FFXIV Private Use Area boxed letters (`U+E071`–`U+E08A`), boxed/outlined/Roman numbers, Unicode enclosed/squared/circled/regional-indicator letters, mathematical alphabets, fullwidth text, and small caps into searchable ASCII while extracting venue titles.
- **Multi-Shouter Consolidation:** Deduplicates repeated venue ads posted by different shouters across worlds by canonical housing address (`World + District + Ward + Plot [+ Apt/Sub]`), extracted URL (`carrd.co`, custom domains, Discord), and normalized text similarity.
- **Keyword Tagging & Filtering:** Auto-tags ratings (`18+`, `21+`, `NSFW`, `SFW`), gambling (`Gamba`, `DR`/`Deathroll`, `DRTs`, `Bingo`, `BJ`, `50/50`, `Giveaways`), entertainment (`DJ`, `Music`, `Open Stage`, `Gpose`, `Courtesans`), venue types (`Club`, `Bar`, `Bathhouse`, `Lounge`, `Cafe`, `Casino`, `Festival`), plus user-editable custom tags and blacklists.
- **Lifestream Integration:** Parses messy addresses (`seraph/mist/w9/p5`, `Raff Gob W27P13`, `PrizesLamia|Mist|W21|P30`, `chuculainn 16th ward p13 shiro`, `Mat • LB • W6 • P33`, etc.) into one-click Lifestream travel (`Lifestream.ExecuteCommand`) and clipboard `/li` commands.

## Commands
- `/apf`, `/advpf`, or `/venues` — Toggle the Advanced Party Finder venue browser
- `/apf scan` — Open the browser and trigger a silent PF scan
- `/apf settings` — Open settings (custom tags, blacklist, scan cooldown, button offsets)

## Building
```bash
dotnet run --project AdvancedPartyFinder.Tests/AdvancedPartyFinder.Tests.csproj -c Release
dotnet build AdvancedPartyFinder/AdvancedPartyFinder.csproj -c Release
```
