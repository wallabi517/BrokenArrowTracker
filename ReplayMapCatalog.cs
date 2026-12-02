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

    public static ReplayMapDefinition? Find(int id, string name)
    {
        var key = Normalize(MapWinRateCatalog.Find(name)?.Name ?? name);
        var byName = Maps.FirstOrDefault(map => Normalize(map.Name) == key || Normalize(map.Slug) == key);
        if (byName is not null) return byName;
        var knownName = MapWinRateCatalog.FindByGameId(id);
        return knownName is null ? null : Maps.FirstOrDefault(map => Normalize(map.Name) == Normalize(knownName));
    }

    public static Stream? OpenImage(ReplayMapDefinition map) =>
        Assembly.GetManifestResourceStream(ResourcePrefix + map.Slug + ".png");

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
