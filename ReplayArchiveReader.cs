using System.IO.Compression;
using System.Text.Json;

namespace BrokenArrowSquadTracker;

internal sealed record ReplayPlayer(long Id, string Name, int Team);
internal sealed record ReplayUnit(long NetId, long OwnerId, int UnitTypeId, float X, float Y, float Z)
{
    public IReadOnlyList<int> OptionIds { get; init; } = [];
}
internal sealed record ReplayFrame(long TimeMs, IReadOnlyList<ReplayUnit> Units);
internal enum ReplayPositionSource { Snapshot, Spawn, Transform }
internal sealed record ReplayPosition(long TimeMs, float X, float Y, float Z,
    ReplayPositionSource Source = ReplayPositionSource.Snapshot);
internal sealed record ReplayArchive(string Path, int MapId, string MapName, double DurationSeconds,
    IReadOnlyDictionary<long, ReplayPlayer> Players, IReadOnlyList<ReplayFrame> Frames,
    IReadOnlyDictionary<long, int> MessagesPerSecond, IReadOnlyDictionary<long, List<ReplayPosition>> Positions,
    IReadOnlyDictionary<long, long> DeathTimes, IReadOnlyDictionary<long, ReplayUnit> UnitIdentities,
    IReadOnlyDictionary<long, long> InitiallyEmbarkedUntil);

internal static class ReplayArchiveReader
{
    private static readonly byte[] UnitMarker = [0xFA, 0x0B, 0x00, 0x04, 0x55, 0x6E, 0x69, 0x74];

    public static ReplayArchive Read(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        using var metadata = ReadJson(archive, "metadata.json");
        var root = metadata.RootElement;
        var mapId = root.GetProperty("mapId").GetInt32();
        var mapName = root.GetProperty("mapName").GetString() ?? "Unknown";
        var duration = root.GetProperty("matchDurationSeconds").GetDouble();
        var players = ReadPlayers(archive);
        var frames = ReadFrames(archive);
        using var model = ReadJson(archive, "replay_model.json");
        var details = model.RootElement.GetProperty("Details");
        var infos = details.GetProperty("UnitInfos");
        var identities = new Dictionary<long, ReplayUnit>();
        foreach (var item in details.GetProperty("Units").EnumerateObject())
        {
            var entry = item.Value;
            var id = entry.GetProperty("NetId").GetInt64();
            var index = entry.GetProperty("InfoIndex").GetInt32();
            var owner = entry.GetProperty("ClientId").GetInt64();
            if (index < 0 || index >= infos.GetArrayLength() || !players.ContainsKey(owner)) continue;
            var info = infos[index];
            var type = info.GetProperty("UnitId").GetInt32();
            var options = info.TryGetProperty("Options", out var selected) && selected.ValueKind == JsonValueKind.Array
                ? selected.EnumerateArray().Where(option => option.ValueKind == JsonValueKind.Number && option.TryGetInt32(out _))
                    .Select(option => option.GetInt32()).ToArray()
                : [];
            identities[id] = new ReplayUnit(id, owner, type, float.NaN, float.NaN, float.NaN) { OptionIds = options };
        }
        var positions = new Dictionary<long, List<ReplayPosition>>();
        var victims = model.RootElement.GetProperty("Details").GetProperty("UnitDeaths")
            .EnumerateArray().Select(item => item.GetProperty("VictimNetId").GetInt64()).ToHashSet();
        var deaths = new Dictionary<long, long>();
        var embarked = new Dictionary<long, ReplayPosition>();
        var counts = ReadSession(archive, identities.Keys.ToHashSet(), positions, victims, deaths, embarked);
        foreach (var track in positions.Values) NormalizePositionTrack(track);
        RepairCheckpointPositions(frames, positions);
        var embarkedUntil = embarked.ToDictionary(pair => pair.Key, pair =>
            positions.GetValueOrDefault(pair.Key)?.FirstOrDefault(position =>
            {
                var dx = position.X - pair.Value.X;
                var dz = position.Z - pair.Value.Z;
                return position.TimeMs > pair.Value.TimeMs && dx * dx + dz * dz >= 400;
            })?.TimeMs ?? long.MaxValue);
        return new ReplayArchive(path, mapId, mapName, duration, players, frames, counts, positions, deaths, identities, embarkedUntil);
    }

    private static Dictionary<long, int> ReadSession(ZipArchive archive, HashSet<long> units,
        Dictionary<long, List<ReplayPosition>> positions, HashSet<long> victims, Dictionary<long, long> deaths,
        Dictionary<long, ReplayPosition> embarked)
    {
        var counts = new Dictionary<long, int>();
        var entry = archive.GetEntry("stream/session.bin");
        if (entry is null) return counts;
        using var input = new BufferedStream(entry.Open());
        while (input.ReadByte() is var tag && tag >= 0)
        {
            if (tag != 10) throw new InvalidDataException("Unexpected replay stream record.");
            var length = ReadStreamInteger(input);
            if (length is < 1 or > 16_777_216) throw new InvalidDataException("Invalid replay message length.");
            var payload = new byte[length];
            input.ReadExactly(payload);
            var cursor = 0;
            if (payload[0] != 16) continue;
            cursor++;
            if (!TryReadVarint(payload, ref cursor, out var timestamp) || timestamp > long.MaxValue)
                throw new InvalidDataException("Invalid replay timestamp.");
            var second = (long)timestamp / 1000;
            counts[second] = counts.GetValueOrDefault(second) + 1;
            if (cursor >= payload.Length || payload[cursor++] != 26 ||
                !TryReadVarint(payload, ref cursor, out var bodyLength) ||
                bodyLength != (ulong)(payload.Length - cursor) || bodyLength < 5) continue;
            if (payload[cursor] == 0xD6)
            {
                if (BitConverter.ToUInt16(payload, cursor + 1) == bodyLength - 3)
                    ReadTransformBatch(payload, cursor + 3, (long)timestamp, units, positions);
                continue;
            }
            if (payload[cursor + 1] != 0) continue;
            var size = BitConverter.ToUInt16(payload, cursor + 2);
            if (size != bodyLength - 4) continue;
            // D1 component positions can differ from the simultaneous D6 world transform
            // by several kilometers. They are not reliable anchors for map markers.
            if (payload[cursor] == 0xD2)
                ReadUnitSpawn(payload, cursor + 4, (long)timestamp, units, positions, embarked);
            else if (payload[cursor] == 0xD4 && payload[cursor + 4] == 8)
            {
                cursor += 5;
                if (TryReadVarint(payload, ref cursor, out var entity) && entity <= long.MaxValue &&
                    victims.Contains((long)entity))
                    deaths.TryAdd((long)entity, (long)timestamp);
            }
        }
        return counts;
    }

    private static void ReadUnitSpawn(byte[] data, int cursor, long time, HashSet<long> units,
        Dictionary<long, List<ReplayPosition>> positions, Dictionary<long, ReplayPosition> embarked)
    {
        if (cursor > data.Length - 7 || data[cursor] != 0xFD || data[cursor + 1] != 5 ||
            data[cursor + 2] != 4 || !data.AsSpan(cursor + 3, 4).SequenceEqual("Unit"u8)) return;
        cursor += 7;
        if (!TryReadVarint(data, ref cursor, out var encoded) || (encoded & 1) != 0 ||
            !TryReadVarint(data, ref cursor, out _) ||
            !TryReadVarint(data, ref cursor, out var size) || data.Length - cursor < 12 ||
            size > (ulong)(data.Length - cursor - 12)) return;
        var id = (long)(encoded >> 1);
        if (!units.Contains(id)) return;
        var end = cursor + (int)size;
        TryParseUnitPayload(data, cursor, end, out _, out _, out _, out var parent);
        cursor = end;
        var point = new Point3(BitConverter.ToSingle(data, cursor), BitConverter.ToSingle(data, cursor + 4),
            BitConverter.ToSingle(data, cursor + 8), true);
        if (!IsMapPosition(point)) return;
        var position = new ReplayPosition(time, point.X, point.Y, point.Z, ReplayPositionSource.Spawn);
        AddPosition(positions, id, position);
        if (parent != id && units.Contains(parent)) embarked.TryAdd(id, position);
    }

    private static void ReadTransformBatch(byte[] data, int cursor, long time, HashSet<long> units,
        Dictionary<long, List<ReplayPosition>> positions)
    {
        if (!TryReadVarint(data, ref cursor, out _) || !TryReadVarint(data, ref cursor, out _) ||
            !TryReadVarint(data, ref cursor, out var count) || count > (ulong)((data.Length - cursor) / 2)) return;
        var pending = new Dictionary<long, ReplayPosition>();
        for (ulong i = 0; i < count; i++)
        {
            if (!TryReadVarint(data, ref cursor, out var encoded) || cursor >= data.Length) return;
            int flags = data[cursor++];
            ulong link = 0;
            if (flags == 0)
            {
                if (cursor >= data.Length) return;
                var mode = data[cursor++];
                if (mode is 1 or 2)
                {
                    if (!TryReadVarint(data, ref cursor, out link)) return;
                    flags = 255;
                }
                else if (mode != 0) return;
            }
            var id = (long)(encoded >> 1);
            var known = (encoded & 1) == 0 && units.Contains(id);
            var previous = known ? pending.GetValueOrDefault(id) ?? positions.GetValueOrDefault(id)?.LastOrDefault() : null;
            var x = previous?.X ?? float.NaN;
            var y = previous?.Y ?? float.NaN;
            var z = previous?.Z ?? float.NaN;
            for (var component = 0; component < 10; component++)
            {
                if ((flags & (1 << Math.Min(component, 7))) == 0) continue;
                if (cursor > data.Length - 4) return;
                if (component == 0) x = BitConverter.ToSingle(data, cursor);
                if (component == 1) y = BitConverter.ToSingle(data, cursor);
                if (component == 2) z = BitConverter.ToSingle(data, cursor);
                cursor += 4;
            }
            if (known && link == 0 && (flags & 7) != 0 && IsMapPosition(new Point3(x, y, z, true)))
                pending[id] = new ReplayPosition(time, x, y, z, ReplayPositionSource.Transform);
        }
        if (cursor != data.Length) return;
        foreach (var (id, position) in pending) AddPosition(positions, id, position);
    }

    private static void AddPosition(Dictionary<long, List<ReplayPosition>> positions, long id, ReplayPosition position)
    {
        if (!positions.TryGetValue(id, out var track)) positions[id] = track = [];
        track.Add(position);
    }

    private static int ReadStreamInteger(Stream input)
    {
        var value = 0;
        for (var shift = 0; shift < 28; shift += 7)
        {
            var next = input.ReadByte();
            if (next < 0) break;
            value |= (next & 127) << shift;
            if (next < 128) return value;
        }
        throw new InvalidDataException("Invalid replay message length.");
    }

    private static void NormalizePositionTrack(List<ReplayPosition> track)
    {
        if (track.Count < 2) return;
        var kept = 0;
        for (var index = 0; index < track.Count; index++)
        {
            var sample = track[index];
            if (AtOrigin(sample.X, sample.Z)) continue;
            if (kept > 0 && track[kept - 1].TimeMs == sample.TimeMs)
                track[kept - 1] = sample;
            else
                track[kept++] = sample;
        }
        track.RemoveRange(kept, track.Count - kept);

        // Repeated horizontal coordinates can accompany rotation or height changes.
        // Reserve the last second for the next horizontal update rather than
        // treating those repeated coordinates as a new movement anchor each time.
        kept = 0;
        for (var index = 0; index < track.Count;)
        {
            var first = track[index++];
            var last = first;
            while (index < track.Count && track[index].Source != ReplayPositionSource.Spawn &&
                Math.Abs(track[index].X - first.X) <= 0.25f && Math.Abs(track[index].Z - first.Z) <= 0.25f)
                last = track[index++];
            track[kept++] = first;
            if (last.TimeMs == first.TimeMs) continue;
            var holdEnd = index < track.Count ? Math.Min(last.TimeMs, track[index].TimeMs - 1000) : last.TimeMs;
            if (holdEnd > first.TimeMs) track[kept++] = last with { TimeMs = holdEnd };
        }
        track.RemoveRange(kept, track.Count - kept);

        kept = 0;
        for (var index = 0; index < track.Count; index++)
        {
            var sample = track[index];
            if (kept > 0 && index + 1 < track.Count && sample.Source != ReplayPositionSource.Spawn)
            {
                var before = track[kept - 1];
                var after = track[index + 1];
                if (after.TimeMs - before.TimeMs <= 3500 &&
                    !CanConnect(before, sample) && !CanConnect(sample, after) && CanConnect(before, after))
                    continue;
            }
            track[kept++] = sample;
        }
        track.RemoveRange(kept, track.Count - kept);

        static bool CanConnect(ReplayPosition a, ReplayPosition b)
        {
            var reach = 18 + 0.85 * Math.Abs(b.TimeMs - a.TimeMs);
            var dx = (double)b.X - a.X;
            var dz = (double)b.Z - a.Z;
            return dx * dx + dz * dz <= reach * reach;
        }
    }

    private static bool AtOrigin(float x, float z) => Math.Abs(x) < 1 && Math.Abs(z) < 1;

    private static void RepairCheckpointPositions(List<ReplayFrame> frames,
        Dictionary<long, List<ReplayPosition>> tracks)
    {
        var lastGood = new Dictionary<long, ReplayPosition>();
        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames[index];
            var units = new List<ReplayUnit>(frame.Units.Count);
            foreach (var unit in frame.Units)
            {
                var world = tracks.TryGetValue(unit.NetId, out var track)
                    ? track.LastOrDefault(point => point.TimeMs <= frame.TimeMs) : null;
                var following = track?.FirstOrDefault(point => point.TimeMs > frame.TimeMs);
                var atOrigin = AtOrigin(unit.X, unit.Z);
                if (!atOrigin && world is not null && following is not null &&
                    frame.TimeMs - world.TimeMs <= 60_000 && following.TimeMs - frame.TimeMs <= 60_000)
                {
                    var fraction = (double)(frame.TimeMs - world.TimeMs) / (following.TimeMs - world.TimeMs);
                    var x = world.X + (float)(fraction * (following.X - world.X));
                    var z = world.Z + (float)(fraction * (following.Z - world.Z));
                    var span = Math.Sqrt(Math.Pow(following.X - world.X, 2) + Math.Pow(following.Z - world.Z, 2));
                    var tolerance = Math.Max(120, span * 0.5);
                    if (Math.Pow(unit.X - x, 2) + Math.Pow(unit.Z - z, 2) > tolerance * tolerance)
                    {
                        var y = world.Y + (float)(fraction * (following.Y - world.Y));
                        units.Add(unit with { X = x, Y = y, Z = z });
                        lastGood[unit.NetId] = new(frame.TimeMs, x, y, z);
                        continue;
                    }
                }
                if (!atOrigin)
                {
                    lastGood[unit.NetId] = new(frame.TimeMs, unit.X, unit.Y, unit.Z);
                    units.Add(unit);
                    continue;
                }

                // The checkpoint can retain a unit while exporting a zero position.
                // Keep its last confirmed world position when available.
                var sample = lastGood.GetValueOrDefault(unit.NetId);
                if (world is not null && (sample is null || world.TimeMs >= sample.TimeMs))
                    sample = world;
                if (sample is not null)
                    units.Add(unit with { X = sample.X, Y = sample.Y, Z = sample.Z });
            }
            frames[index] = frame with { Units = units };
        }
    }

    public static string? FindLatestReplay()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var parent = Directory.GetParent(local)?.FullName;
        if (parent is null) return null;
        var directory = Path.Combine(parent, "LocalLow", "SteelBalalaikaStudio", "BrokenArrow", "Downloads", "Replays");
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.replay.zip").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
    }

    private static Dictionary<long, ReplayPlayer> ReadPlayers(ZipArchive archive)
    {
        using var json = ReadJson(archive, "players.json");
        var result = new Dictionary<long, ReplayPlayer>();
        foreach (var player in json.RootElement.GetProperty("players").EnumerateArray())
        {
            var id = player.GetProperty("id").GetInt64();
            var name = player.GetProperty("name").GetString() ?? id.ToString();
            var side = player.GetProperty("teamSide").GetString();
            result[id] = new ReplayPlayer(id, name, side == "Bravo" ? 1 : 0);
        }
        return result;
    }

    private static List<ReplayFrame> ReadFrames(ZipArchive archive)
    {
        using var index = ReadJson(archive, "checkpoints/index.json");
        var frames = new List<ReplayFrame>();
        foreach (var item in index.RootElement.GetProperty("checkpoints").EnumerateArray())
        {
            var time = item.GetProperty("TimeMs").GetInt64();
            var path = item.GetProperty("Path").GetString() ?? string.Empty;
            var entry = archive.GetEntry(path) ?? throw new InvalidDataException($"Missing replay checkpoint: {path}");
            using var input = entry.Open();
            using var memory = new MemoryStream();
            input.CopyTo(memory);
            frames.Add(new ReplayFrame(time, ParseUnits(memory.ToArray())));
        }
        return frames;
    }

    private static IReadOnlyList<ReplayUnit> ParseUnits(byte[] data)
    {
        var units = new Dictionary<long, ReplayUnit>();
        var linkedUnits = new List<(long Id, long Owner, int Type, long Parent)>();
        for (var i = 0; i <= data.Length - UnitMarker.Length; i++)
        {
            if (!Matches(data, i, UnitMarker)) continue;
            var cursor = i + UnitMarker.Length;
            if (!TryReadVarint(data, ref cursor, out var encodedNetId) ||
                !TryReadVarint(data, ref cursor, out var encodedOwnerId) ||
                !TryReadVarint(data, ref cursor, out var payloadLength)) continue;
            if (payloadLength > int.MaxValue || cursor + (int)payloadLength > data.Length) continue;
            var end = cursor + (int)payloadLength;
            if (TryParseUnitPayload(data, cursor, end, out var typeId, out var ownerId, out var position, out var parentId))
            {
                var netId = (long)(encodedNetId >> 1);
                var headerOwner = (long)(encodedOwnerId >> 1);
                if (ownerId == 0) ownerId = headerOwner;
                if (netId > 0 && ownerId > 0 && typeId > 0)
                {
                    if (IsMapPosition(position))
                        units[netId] = new ReplayUnit(netId, ownerId, typeId, position.X, position.Y, position.Z);
                    else if (parentId > 0)
                        linkedUnits.Add((netId, ownerId, typeId, parentId));
                }
            }
            i = Math.Max(i, end - 1);
        }
        foreach (var link in linkedUnits)
        {
            if (units.TryGetValue(link.Parent, out var parent) && parent.OwnerId == link.Owner)
                units.TryAdd(link.Id, new ReplayUnit(link.Id, link.Owner, link.Type, parent.X, parent.Y, parent.Z));
        }
        return units.Values.ToArray();
    }

    private static bool TryParseUnitPayload(byte[] data, int start, int end, out int typeId, out long ownerId, out Point3 position, out long parentId)
    {
        typeId = 0; ownerId = 0; position = default;
        parentId = 0;
        var cursor = start;
        while (cursor < end && TryReadVarint(data, ref cursor, out var tag))
        {
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (field == 1 && wire == 0 && TryReadVarint(data, ref cursor, out var value)) typeId = (int)value;
            else if (field == 4 && wire == 0 && TryReadVarint(data, ref cursor, out value)) ownerId = (long)value;
            else if (field == 2 && wire == 2 && TryReadVarint(data, ref cursor, out var length))
            {
                if (length > int.MaxValue || cursor + (int)length > end) return false;
                TryReadPosition(data, cursor, cursor + (int)length, out position);
                cursor += (int)length;
            }
            else if (field == 9 && wire == 2)
            {
                if (!TryReadVarint(data, ref cursor, out var linkLength) || linkLength > (ulong)(end - cursor)) return false;
                var linkEnd = cursor + (int)linkLength;
                if (cursor < linkEnd && data[cursor++] == 8 &&
                    TryReadVarint(data, ref cursor, out var linkedId) && cursor == linkEnd && linkedId <= int.MaxValue)
                    parentId = (long)linkedId;
                cursor = linkEnd;
            }
            else if (!SkipField(data, ref cursor, end, wire)) return false;
        }
        return typeId > 0 && (position.Found || parentId > 0);
    }

    private static bool TryReadPosition(byte[] data, int start, int end, out Point3 position)
    {
        position = default;
        var cursor = start;
        ulong mode = 0;
        while (cursor < end && TryReadVarint(data, ref cursor, out var tag))
        {
            var field = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (field == 1 && wire == 0)
            {
                if (!TryReadVarint(data, ref cursor, out mode) || cursor > end) return false;
                continue;
            }
            if (field == 2 && wire == 2)
            {
                if (!TryReadVarint(data, ref cursor, out var length) || length > (ulong)(end - cursor)) return false;
                if (mode is 3 or 4 or 5 or 6 or 10 or 25 && length == 16)
                {
                    position = new Point3(BitConverter.ToSingle(data, cursor), BitConverter.ToSingle(data, cursor + 4),
                        BitConverter.ToSingle(data, cursor + 8), true);
                    return true;
                }
                // Mode 2 carries a structured route. Its first waypoint is a position
                // estimate for the checkpoint when an exact transform is unavailable.
                if (mode == 2 && length >= 17 && data[cursor] == 10 && data[cursor + 1] == 15 &&
                    data[cursor + 2] == 13 && data[cursor + 7] == 21 && data[cursor + 12] == 29)
                {
                    position = new Point3(BitConverter.ToSingle(data, cursor + 3), BitConverter.ToSingle(data, cursor + 8),
                        BitConverter.ToSingle(data, cursor + 13), true);
                    return true;
                }
                cursor += (int)length;
                continue;
            }
            if (!SkipField(data, ref cursor, end, wire)) return false;
        }
        return false;
    }

    private static bool SkipField(byte[] data, ref int cursor, int end, int wire)
    {
        switch (wire)
        {
            case 0: return TryReadVarint(data, ref cursor, out _);
            case 1: cursor += 8; break;
            case 2:
                if (!TryReadVarint(data, ref cursor, out var length) || length > int.MaxValue) return false;
                cursor += (int)length; break;
            case 5: cursor += 4; break;
            default: return false;
        }
        return cursor <= end;
    }

    private static bool TryReadVarint(byte[] data, ref int cursor, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64 && cursor < data.Length; shift += 7)
        {
            var current = data[cursor++];
            value |= (ulong)(current & 0x7F) << shift;
            if ((current & 0x80) == 0) return true;
        }
        return false;
    }

    private static bool Matches(byte[] data, int offset, byte[] value)
    {
        for (var i = 0; i < value.Length; i++) if (data[offset + i] != value[i]) return false;
        return true;
    }

    private static bool IsMapPosition(Point3 point) => point.Found && float.IsFinite(point.X) && float.IsFinite(point.Y) &&
        float.IsFinite(point.Z) && point.X is >= -1000 and <= 15000 && point.Z is >= -1000 and <= 12000;

    private static JsonDocument ReadJson(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path) ?? throw new InvalidDataException($"Missing replay file: {path}");
        using var stream = entry.Open();
        return JsonDocument.Parse(stream);
    }

    private readonly record struct Point3(float X, float Y, float Z, bool Found);
}
