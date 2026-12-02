namespace BrokenArrowSquadTracker;

internal static class ReplayTimeline
{
    public static ReplayFrame At(ReplayArchive replay, long timeMs, Func<int, int>? getCategory = null)
    {
        timeMs = Math.Max(0, timeMs);
        var frame = replay.Frames.LastOrDefault(item => item.TimeMs <= timeMs)
            ?? new ReplayFrame(0, []);
        var nextFrame = replay.Frames.FirstOrDefault(item => item.TimeMs > timeMs);
        var nextUnits = nextFrame?.Units.ToDictionary(unit => unit.NetId);
        var currentIds = frame.Units.Select(unit => unit.NetId).ToHashSet();
        var visibleUnits = frame.Units.Select(unit => (Unit: unit, InitialTime: frame.TimeMs)).ToList();
        foreach (var unit in replay.UnitIdentities.Values)
        {
            if (currentIds.Contains(unit.NetId) ||
                !replay.Positions.TryGetValue(unit.NetId, out var upcomingTrack)) continue;
            // A stream-only unit needs an end boundary or a following snapshot
            // confirming that it remains present.
            var recentlySeen = upcomingTrack.LastOrDefault(item => item.TimeMs <= timeMs);
            var continuesAcrossBoundary = recentlySeen is not null && timeMs - recentlySeen.TimeMs <= 3500 &&
                (upcomingTrack.Any(item => item.TimeMs > timeMs && item.TimeMs - timeMs <= 3500) ||
                 replay.DeathTimes.TryGetValue(unit.NetId, out var imminentDeath) &&
                 imminentDeath > timeMs && imminentDeath - timeMs <= 3500);
            if (!continuesAcrossBoundary && nextUnits?.ContainsKey(unit.NetId) != true &&
                (!replay.DeathTimes.TryGetValue(unit.NetId, out var streamDeath) || streamDeath <= timeMs ||
                 (nextFrame is not null && streamDeath > nextFrame.TimeMs))) continue;
            var first = continuesAcrossBoundary ? recentlySeen :
                upcomingTrack.FirstOrDefault(item => item.TimeMs > frame.TimeMs && item.TimeMs <= timeMs);
            if (first is null) continue;
            visibleUnits.Add((unit with { X = first.X, Y = first.Y, Z = first.Z }, first.TimeMs));
        }
        var units = visibleUnits.Where(entry =>
            replay.InitiallyEmbarkedUntil.GetValueOrDefault(entry.Unit.NetId) <= timeMs &&
            (!replay.DeathTimes.TryGetValue(entry.Unit.NetId, out var death) || death > timeMs)).Select(entry =>
        {
            var unit = entry.Unit;
            replay.Positions.TryGetValue(unit.NetId, out var track);
            var before = track?.LastOrDefault(item => item.TimeMs <= timeMs &&
                (item.TimeMs > entry.InitialTime || entry.InitialTime - item.TimeMs <= 3500))
                ?? new ReplayPosition(entry.InitialTime, unit.X, unit.Y, unit.Z);
            var after = track?.FirstOrDefault(item => item.TimeMs > timeMs);
            var endsAtCheckpoint = false;
            if (nextFrame is not null && (after is null || after.TimeMs >= nextFrame.TimeMs))
            {
                after = nextUnits!.TryGetValue(unit.NetId, out var next)
                    ? new ReplayPosition(nextFrame.TimeMs, next.X, next.Y, next.Z) : null;
                endsAtCheckpoint = after is not null;
            }
            if (after is not null)
            {
                var gap = (after.TimeMs - before.TimeMs) / 1000d;
                var dx = after.X - before.X;
                var dz = after.Z - before.Z;
                var category = getCategory?.Invoke(unit.UnitTypeId) ?? 0;
                var speedLimit = category == 6 ? 800 : category == 5 ? 150 : 75;
                // A checkpoint is the next known position for units with sparse updates.
                // Bridge to it at plausible speeds so those units do not all jump at the boundary.
                if (gap <= 0 || (!endsAtCheckpoint && gap > 12) ||
                    dx * dx + dz * dz > Math.Pow(speedLimit * gap, 2))
                    after = null;
            }
            var fraction = after is null ? 0f : (float)((double)(timeMs - before.TimeMs) / (after.TimeMs - before.TimeMs));
            return after is null ? unit with { X = before.X, Y = before.Y, Z = before.Z } : unit with
            {
                X = before.X + (after.X - before.X) * fraction,
                Y = before.Y + (after.Y - before.Y) * fraction,
                Z = before.Z + (after.Z - before.Z) * fraction
            };
        }).ToArray();
        return new ReplayFrame(timeMs, units);
    }
}
