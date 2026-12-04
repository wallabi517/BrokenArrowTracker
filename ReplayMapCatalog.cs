using System.Reflection;
using System.Text.Json;

namespace BrokenArrowSquadTracker;

internal sealed record ReplayObjective(string Label, float U, float V);
internal sealed record ReplayMapDefinition(string Slug, string Name, float West, float North, float Width,
    float Height, ReplayObjective[] Objectives);

internal static class ReplayMapCatalog
{
    private const string ResourcePrefix = "BrokenArrowSquadTracker.Assets.Maps.";
    private static readonly Assembly Assembly = typeof(ReplayMapCatalog).Assembly;
    private static readonly ReplayMapDefinition[] Maps = Load();
    // Korean names from the game's localization table.
    private static readonly Dictionary<string, string> KoreanNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Baltiisk Peninsula"] = "발티스크 반도",
        ["Black Coast"] = "검은 해안",
        ["Riga Airport"] = "리가 공항",
        ["Meandering River"] = "굽이치는 강",
        ["The Dam"] = "댐",
        ["Cold Harbor"] = "콜드 하버",
        ["Chkalovsk Airbase"] = "치칼롭스크 공군기지",
        ["Highway of Death"] = "죽음의 고속도로",
        ["Dead Center"] = "한복판",
        ["Oil Rush"] = "석유 쟁탈전",
        ["Suwalki Gap"] = "수바우키 회랑",
        ["Jelgavas Pils"] = "옐가바 궁전",
        ["Snow Castle"] = "눈의 성채",
        ["Klaipeda Rift"] = "클라이페다 균열 지대",
        ["Ruda Forest"] = "루다 숲",
        ["Bay of Winds"] = "바람의 만",
        ["Chernyakhovsky District"] = "체르냐홉스키 지구",
        ["Ignalina Powerplant"] = "이그날리나 발전소",
        ["Kaliningrad"] = "칼리닌그라드",
        ["Kadaga Military Base"] = "카다가 군 기지",
        ["Coal Mountain"] = "석탄 산",
        ["Daugavpils"] = "다우가우필스",
    };

    public static string KoreanName(string name) => KoreanNames.GetValueOrDefault(name, name);
    private static readonly Dictionary<string, string> SceneSlugs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Airbase"] = "chkalovsk-airbase", ["Airport"] = "riga-airport", ["Baltiisk"] = "baltiisk-peninsula",
        ["CentralVillage"] = "dead-center", ["Chernyakhovsk"] = "chernyakhovsky-district", ["Coast"] = "black-coast",
        ["Dam"] = "the-dam", ["Frontiers"] = "highway-of-death", ["Jelgava"] = "jelgavas-pils",
        ["KadagaMilitaryBase"] = "kadaga-military-base", ["Klaipeda"] = "klaipeda-rift", ["Kombinat"] = "daugavpils",
        ["Narva"] = "snow-castle", ["OilRefinery"] = "oil-rush", ["Parnu"] = "bay-of-winds",
        ["River"] = "meandering-river", ["Ruda"] = "ruda-forest", ["Suwalki"] = "suwalki-gap",
        ["TallinnHarbour"] = "cold-harbor"
    };

    public static ReplayMapDefinition? Find(int id, string name)
    {
        var normalizedName = Normalize(name);
        var key = Normalize(MapWinRateCatalog.Find(name)?.Name ?? SceneSlugs.GetValueOrDefault(normalizedName) ?? name);
        var byName = Maps.FirstOrDefault(map => Normalize(map.Name) == key || Normalize(map.Slug) == key);
        if (byName is not null) return byName;
        var knownName = MapWinRateCatalog.FindByGameId(id);
        return knownName is null ? null : Maps.FirstOrDefault(map => Normalize(map.Name) == Normalize(knownName));
    }

    public static Stream? OpenImage(ReplayMapDefinition map) =>
        Assembly.GetManifestResourceStream(ResourcePrefix + map.Slug + ".png");

    public static Stream? OpenThumbnail(ReplayMapDefinition map) =>
        Assembly.GetManifestResourceStream($"BrokenArrowSquadTracker.Assets.MapVote.{map.Slug}.png");

    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    private static ReplayMapDefinition[] Load()
    {
        using var stream = Assembly.GetManifestResourceStream(ResourcePrefix + "catalog.json");
        if (stream is null) return [];
        return JsonSerializer.Deserialize<ReplayMapDefinition[]>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }
}
