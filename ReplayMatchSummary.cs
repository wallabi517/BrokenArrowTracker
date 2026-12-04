using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrokenArrowSquadTracker;

internal sealed record ReplayMatchFile(long? FightId, int MapId, string MapName, double? Duration,
    string? AlphaCountry, string? BravoCountry)
{
    public static ReplayMatchFile Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var metadata = ReadEntry(archive, "metadata.json");
        using var roster = ReadEntry(archive, "players.json");
        var info = metadata?.RootElement ?? default;
        var players = ReplayMatchPage.Field(roster?.RootElement ?? default, "players");
        string? TeamCountry(string side) => players.ValueKind == JsonValueKind.Array
            ? ReplayMatchPage.SingleCountry(players.EnumerateArray()
                .Where(player => ReplayMatchPage.String(player, "teamSide") == side)
                .Select(player => ReplayMatchPage.String(player, "country")))
            : null;
        var fightId = ReplayMatchPage.Integer(info, "fightId");
        if (fightId is null)
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith("fight_", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".replay.zip", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(name.AsSpan(6, name.Length - 17), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                fightId = id;
        }
        var time = ReplayMatchPage.Field(info, "matchDurationSeconds");
        return new(fightId is > 0 ? fightId : null, (int)(ReplayMatchPage.Integer(info, "mapId") ?? 0),
            ReplayMatchPage.String(info, "mapName") ?? "알 수 없는 맵",
            time.ValueKind == JsonValueKind.Number && time.TryGetDouble(out var seconds) ? seconds : null,
            TeamCountry("Alpha"), TeamCountry("Bravo"));
    }

    private static JsonDocument? ReadEntry(ZipArchive archive, string name)
    {
        using var stream = archive.GetEntry(name)?.Open();
        return stream is null ? null : JsonDocument.Parse(stream);
    }
}

internal sealed record ReplayMatchPlayer(string Name, int Team, double? Kd, double? Destruction, double? Losses,
    double? Damage, double? Objectives, double? RatingChange, double? Spawned, double? Refunded,
    double? SupplyToAllies, double? SupplyFromAllies, string? TopUnit);

internal sealed record ReplayMatchPage(int MapId, long? Duration, int? Winner, int? AlphaPoints, int? BravoPoints,
    string? AlphaCountry, string? BravoCountry, int? LocalTeam, DateTimeOffset? PlayedAt,
    ReplayMatchPlayer[] Players)
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly Regex Payload = new("""self\.__next_f\.push\(\[1,("(?:[^"\\]|\\.)*")\]\)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(3));

    public static string Url(long id) => $"https://dash.batrace.top/match/{id.ToString(CultureInfo.InvariantCulture)}";

    public static async Task<ReplayMatchPage?> FetchAsync(long id, string? localName, CancellationToken token)
    {
        using var response = await Http.GetAsync(Url(id), token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(token);
        return await Task.Run(() => Parse(html, id, localName, token), token);
    }

    private static ReplayMatchPage? Parse(string html, long id, string? localName, CancellationToken token)
    {
        var payload = new StringBuilder();
        foreach (Match chunk in Payload.Matches(html))
        {
            token.ThrowIfCancellationRequested();
            payload.Append(JsonSerializer.Deserialize<string>(chunk.Groups[1].Value));
        }

        foreach (var line in payload.ToString().Split('\n'))
        {
            if (!line.Contains("\"initialMatchData\"", StringComparison.Ordinal)) continue;
            token.ThrowIfCancellationRequested();
            var colon = line.IndexOf(':');
            if (colon < 0 || colon + 1 >= line.Length || line[colon + 1] != '[') continue;
            using var row = JsonDocument.Parse(line[(colon + 1)..]);
            if (row.RootElement.GetArrayLength() < 4) continue;
            var props = row.RootElement[3];
            if (Integer(props, "matchId") != id) continue;
            var info = Field(Field(props, "initialMatchData"), "matchInfo");
            if (info.ValueKind != JsonValueKind.Object) continue;
            var specs = Field(props, "initialPlayerSpecs");
            var data = Field(info, "Data");
            var players = data.ValueKind == JsonValueKind.Object ? data.EnumerateObject().ToArray() : [];
            string? TeamCountry(int team) => SingleCountry(players.Where(player => (Integer(player.Value, "TeamId") ?? 0) == team)
                .Select(player => String(Field(specs, player.Name), "country")));
            var local = string.IsNullOrWhiteSpace(localName) ? [] : players.Where(player =>
                string.Equals(String(player.Value, "Name"), localName, StringComparison.Ordinal)).ToArray();
            var score = Field(info, "TeamMatchPoints");
            var start = Integer(info, "StartTime");
            var registry = Field(props, "initialUnitRegistry");
            var options = Field(props, "initialOptionInfoMap");
            return new((int)(Integer(info, "MapId") ?? 0), Integer(info, "TotalPlayTimeInSec"),
                (int?)Integer(info, "WinnerTeam"), (int?)Integer(score, "Alpha"), (int?)Integer(score, "Bravo"),
                TeamCountry(0), TeamCountry(1), local.Length == 1 ? (int?)Integer(local[0].Value, "TeamId") ?? 0 : null,
                start is > 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(start.Value) : null,
                players.Select(entry => ReadPlayer(entry, registry, options)).Where(player => player.Team is 0 or 1).ToArray());
        }
        return null;
    }

    public static string? SingleCountry(IEnumerable<string?> values)
    {
        var countries = values.Select(value => value?.ToUpperInvariant() switch
        {
            "US" or "USA" or "UNITED STATES" => "미국",
            "RU" or "RUS" or "RUSSIA" => "러시아",
            _ => null
        }).Where(country => country is not null).Distinct().ToArray();
        return countries.Length == 1 ? countries[0] : null;
    }

    internal static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    internal static string? String(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static long? Integer(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
    }

    private static double? Number(JsonElement obj, string key)
    {
        var value = Field(obj, key);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : null;
    }

    private static ReplayMatchPlayer ReadPlayer(JsonProperty entry, JsonElement registry, JsonElement options)
    {
        var player = entry.Value;
        var destruction = Number(player, "DestructionScore");
        var losses = Number(player, "LossesScore");
        var reportedKd = Number(player, "DLRatio");
        var kd = reportedKd switch
        {
            -1 => double.PositiveInfinity,
            >= 0 => reportedKd,
            _ when losses > 0 => destruction / losses,
            _ when losses == 0 && Number(player, "Destruction") >= 10 => double.PositiveInfinity,
            _ when losses == 0 => 0,
            _ => null
        };
        return new(String(player, "Name") ?? $"#{entry.Name}", (int?)Integer(player, "TeamId") ?? 0,
            kd, destruction, losses, Number(player, "DamageDealt"), Number(player, "ObjectivesCaptured") ?? 0,
            Number(player, "NewRating") - Number(player, "OldRating"),
            Number(player, "TotalSpawnedUnitScore"), Number(player, "TotalRefundedUnitScore"),
            Number(player, "SupplyPointsConsumedByAllies") ?? 0, Number(player, "SupplyPointsConsumedFromAllies") ?? 0,
            ReadTopUnit(player, registry, options));
    }

    private static string? ReadTopUnit(JsonElement player, JsonElement registry, JsonElement options)
    {
        var units = Field(player, "UnitData");
        if (units.ValueKind != JsonValueKind.Object) return null;
        var top = units.EnumerateObject().Select(entry => entry.Value)
            .Where(unit => Integer(unit, "Id") > 0 && Number(unit, "TotalDamageDealt") > 0)
            .GroupBy(unit => Integer(unit, "Id")!.Value)
            .OrderByDescending(group => group.Sum(unit => Number(unit, "TotalDamageDealt") ?? 0)).FirstOrDefault();
        if (top is null) return null;
        var loadout = Field(top.Last(), "OptionIds");
        if (loadout.ValueKind == JsonValueKind.Array)
            foreach (var option in loadout.EnumerateArray().Reverse())
                if (option.ValueKind == JsonValueKind.Number &&
                    String(Field(options, option.GetRawText()), "replaceUnitName") is { Length: > 0 } variant)
                    return variant;
        var definition = Field(registry, top.Key.ToString(CultureInfo.InvariantCulture));
        return String(definition, "hudName") ?? String(definition, "name") ?? $"#{top.Key}";
    }
}
