using AdvancedPartyFinder.Core.Models;
namespace AdvancedPartyFinder.Core.Parsing;

/// <summary>Lightweight description of a ward/plot/apartment anchor found by <see cref="LocationParser"/>.</summary>
internal readonly record struct HousingAnchorInfo(int StartIndex, int Length, HousingDistrict? InlineDistrict);
