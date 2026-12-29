using System.Collections.Generic;

namespace Magpie.Extensions.Newznab;

internal static class NewznabPresets
{
    public static readonly IReadOnlyList<NewznabPreset> All =
    [
        new("native-newznab", "Newznab", string.Empty),
        new("native-nzbgeek", "NZBGeek", "https://api.nzbgeek.info"),
        new("native-drunkenslug", "DrunkenSlug", "https://drunkenslug.com"),
        new("native-ninjacentral", "NinjaCentral", "https://ninjacentral.co.za"),
        new("native-nzbfinder", "NZBFinder", "https://nzbfinder.ws"),
        new("native-nzblife", "Nzb.life", "https://api.nzb.life"),
        new("native-althub", "AltHUB", "https://api.althub.co.za"),
        new("native-nzbplanet", "NZBPlanet", "https://api.nzbplanet.net"),
        new("native-scenenzbs", "SceneNZBs", "https://scenenzbs.com"),
        new("native-abnzb", "abNZB", "https://abnzb.com"),
        new("native-tabularasa", "Tabula Rasa", "https://www.tabula-rasa.pw", "/api/v1/api"),
        new("native-miatrix", "Miatrix", "https://www.miatrix.com"),
        new("native-dognzb", "DOGnzb", "https://api.dognzb.cr"),
    ];
}
