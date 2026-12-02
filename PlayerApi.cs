using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BrokenArrowSquadTracker;

public sealed class PlayerApi
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly ConcurrentDictionary<string, CacheEntry> cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim requestSlots = new(4, 4);
    public PlayerApi() => http.DefaultRequestHeaders.UserAgent.ParseAdd("ArrowScope-SquadTracker/0.4 (+local desktop tool)");

    public async Task<PlayerResult?> SearchAsync(string name, CancellationToken ct, string? playerId = null)
    {
        var key = string.IsNullOrWhiteSpace(playerId) ? name.Trim() : $"id:{playerId}";
        if (cache.TryGetValue(key, out var cached) && cached.ExpiresUtc > DateTime.UtcNow) return cached.Result;

        await requestSlots.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(key, out cached) && cached.ExpiresUtc > DateTime.UtcNow) return cached.Result;
            var result = await SearchCoreAsync(name.Trim(), playerId, ct);
            DiagnosticLog.Write("BATRACE", result is null ? $"not-found name={name} id={playerId ?? "-"}" :
                $"matched query={name} id={playerId ?? "-"} name={result.Name} steam={result.SteamId ?? "-"} " +
                $"kd={result.Kd?.ToString("0.00") ?? "-"} turtle={result.TurtleIndex?.ToString("0.0") ?? "-"} " +
                $"recent={result.RecentWins ?? 0}W/{result.RecentLosses ?? 0}L/{result.RecentDraws ?? 0}D/{result.RecentGames ?? 0}");
            cache[key] = new CacheEntry(result, DateTime.UtcNow.Add(result is null ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5)));
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("BATRACE", $"error name={key} message={ex.Message}");
            throw;
        }
        finally { requestSlots.Release(); }
    }

    private async Task<PlayerResult?> SearchCoreAsync(string name, string? playerId, CancellationToken ct)
    {
        var query = string.IsNullOrWhiteSpace(playerId) ? name : playerId;
        var url = $"https://dash.batrace.top/api/players/search?q={Uri.EscapeDataString(query)}&limit=8";
        var root = JsonNode.Parse(await http.GetStringAsync(url, ct));
        var players = root?["players"]?.AsArray();
        if (players is null || players.Count == 0) return null;
        var objects = players.OfType<JsonObject>().ToArray();
        var candidate = objects.FirstOrDefault(p =>
            (!string.IsNullOrWhiteSpace(playerId) && string.Equals(Read(p, "id"), playerId, StringComparison.Ordinal)) ||
            (string.IsNullOrWhiteSpace(playerId) && string.Equals(Read(p, "name"), name, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(Read(p, "steam_id"), name, StringComparison.Ordinal));
        if (candidate is null) return null;
        var id = Read(candidate, "id") ?? "-";
        var details = await ReadDetailedStatsAsync(id, ct);
        var steamId = Read(candidate, "steam_id") ?? details.SteamId;
        var avatarUrl = await ReadSteamAvatarAsync(steamId, ct);
        return new(Read(candidate, "name") ?? name, id, steamId,
            details.Elo ?? Number(candidate, "rating"), details.Rank ?? Int(candidate, "rank"),
            details.Level ?? Int(candidate, "level"), details.RatingGames ?? Int(candidate, "rating_games"),
            details.Kd, details.Turtle, avatarUrl, Date(candidate, "updated_at"), "BATrace")
        {
            RecentWins = details.RecentWins,
            RecentLosses = details.RecentLosses,
            RecentDraws = details.RecentDraws,
            RecentGames = details.RecentGames
        };
    }

    private async Task<string?> ReadSteamAvatarAsync(string? steamId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(steamId)) return null;
        try
        {
            var xml = await http.GetStringAsync($"https://steamcommunity.com/profiles/{Uri.EscapeDataString(steamId)}?xml=1", ct);
            var match = Regex.Match(xml, "<avatarMedium><!\\[CDATA\\[(?<url>.*?)\\]\\]></avatarMedium>", RegexOptions.Singleline);
            return match.Success ? match.Groups["url"].Value : null;
        }
        catch { return null; }
    }

    private async Task<DetailedStats> ReadDetailedStatsAsync(string id, CancellationToken ct)
    {
        try
        {
            var html = await http.GetStringAsync($"https://dash.batrace.top/player/{Uri.EscapeDataString(id)}", ct);
            var text = html.Replace("\\\"", "\"");
            var turtle = ParseDouble(Regex.Match(text, "\"maggotStats\":\\{\"score\":\"(?<v>-?[0-9.]+)\"").Groups["v"].Value);
            var info = Regex.Match(text, "\"playerData\":\\{\"info\":\\{(?<body>.*?)\\},\"statInfo\"", RegexOptions.Singleline).Groups["body"].Value;
            var scorePattern = $"\"{Regex.Escape(id)}\":\\{{\"Id\":{Regex.Escape(id)},.*?\"DestructionScore\":(?<dealt>[0-9.]+),\"LossesScore\":(?<lost>[0-9.]+)";
            var matches = Regex.Matches(text, scorePattern, RegexOptions.Singleline).Cast<Match>().Take(30).ToArray();
            var dealt = matches.Sum(match => ParseDouble(match.Groups["dealt"].Value) ?? 0);
            var lost = matches.Sum(match => ParseDouble(match.Groups["lost"].Value) ?? 0);
            double? kd = matches.Length == 0 ? null : lost == 0 ? dealt : dealt / lost;
            var currentRating = matches.Select(match => ParseDouble(
                Regex.Match(match.Value, "\\\"NewRating\\\":(?<v>[0-9.]+)").Groups["v"].Value))
                .Where(value => value is not null).LastOrDefault();
            var recent = ReadRecentRecord(text, id);
            return new DetailedStats(kd, turtle, DetailDouble(info, "rating") ?? currentRating, DetailInt(info, "rank"),
                DetailInt(info, "level"), DetailInt(info, "ratingGames"), DetailString(info, "steamId"),
                recent.Wins, recent.Losses, recent.Draws, recent.Games);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("BATRACE", $"detail-error id={id} message={ex.Message}");
            return new DetailedStats(null, null, null, null, null, null, null, null, null, null, null);
        }
    }

    private static RecentRecord ReadRecentRecord(string text, string playerId)
    {
        var matchIdsBody = Regex.Match(text, "\\\"matchIds\\\":\\[(?<ids>.*?)\\]", RegexOptions.Singleline)
            .Groups["ids"].Value;
        var matchIds = Regex.Matches(matchIdsBody, "\\\"(?<id>\\d+)\\\"")
            .Select(match => match.Groups["id"].Value).Distinct().ToArray();
        var positions = matchIds.Select(matchId =>
        {
            var token = $"\"{matchId}\":{{";
            return (MatchId: matchId, Position: text.IndexOf(token, StringComparison.Ordinal));
        }).Where(item => item.Position >= 0).OrderBy(item => item.Position).ToArray();
        var games = new List<(long EndTime, bool? Won)>();
        for (var index = 0; index < positions.Length; index++)
        {
            var start = positions[index].Position;
            var end = index + 1 < positions.Length ? positions[index + 1].Position :
                text.IndexOf(",\"stbid\"", start, StringComparison.Ordinal);
            if (end < 0) end = text.Length;
            var body = text[start..end];
            var playerToken = $"\"{playerId}\":{{";
            var playerStart = body.IndexOf(playerToken, StringComparison.Ordinal);
            if (playerStart < 0) continue;
            var playerEnd = body.IndexOf('}', playerStart + playerToken.Length);
            if (playerEnd < 0) continue;
            var player = body[playerStart..playerEnd];
            var endTime = long.TryParse(Regex.Match(body, "\\\"EndTime\\\":(?<v>\\d+)").Groups["v"].Value,
                out var parsedEndTime) ? parsedEndTime : 0;
            var victoryLevel = int.TryParse(Regex.Match(body, "\\\"VictoryLevel\\\":(?<v>\\d+)").Groups["v"].Value,
                out var parsedVictoryLevel) ? parsedVictoryLevel : -1;
            if (victoryLevel == 40)
            {
                games.Add((endTime, null));
                continue;
            }
            var winnerTeam = int.TryParse(Regex.Match(body, "\\\"WinnerTeam\\\":(?<v>\\d+)").Groups["v"].Value,
                out var parsedWinnerTeam) ? parsedWinnerTeam : 0;
            var playerTeam = int.TryParse(Regex.Match(player, "\\\"TeamId\\\":(?<v>\\d+)").Groups["v"].Value,
                out var parsedPlayerTeam) ? parsedPlayerTeam : 0;
            games.Add((endTime, winnerTeam == playerTeam));
        }
        var recent = games.OrderByDescending(game => game.EndTime).Take(10).ToArray();
        return new RecentRecord(recent.Count(game => game.Won is true),
            recent.Count(game => game.Won is false), recent.Count(game => game.Won is null), recent.Length);
    }

    private static double? DetailDouble(string body, string name) => ParseDouble(
        Regex.Match(body, $"\"{Regex.Escape(name)}\":(?<v>-?[0-9.]+)").Groups["v"].Value);
    private static int? DetailInt(string body, string name) =>
        int.TryParse(Regex.Match(body, $"\"{Regex.Escape(name)}\":(?<v>-?[0-9]+)").Groups["v"].Value,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
    private static string? DetailString(string body, string name)
    {
        var value = Regex.Match(body, $"\"{Regex.Escape(name)}\":\"(?<v>[^\"]+)\"").Groups["v"].Value;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static double? ParseDouble(string value) =>
        double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : null;

    private static string? Read(JsonObject value, string key) =>
        value.TryGetPropertyValue(key, out var node) && node is not null ? node.ToString() : null;
    private static double? Number(JsonObject value, string key) =>
        double.TryParse(Read(value, key), NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static int? Int(JsonObject value, string key) =>
        int.TryParse(Read(value, key), NumberStyles.Any, CultureInfo.InvariantCulture, out var result) ? result : null;
    private static DateTimeOffset? Date(JsonObject value, string key) =>
        DateTimeOffset.TryParse(Read(value, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result) ? result : null;
    private sealed record CacheEntry(PlayerResult? Result, DateTime ExpiresUtc);
    private sealed record DetailedStats(double? Kd, double? Turtle, double? Elo, int? Rank, int? Level,
        int? RatingGames, string? SteamId, int? RecentWins, int? RecentLosses, int? RecentDraws, int? RecentGames);
    private sealed record RecentRecord(int Wins, int Losses, int Draws, int Games);
}
