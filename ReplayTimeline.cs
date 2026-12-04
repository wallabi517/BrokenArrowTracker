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
            var upcomingIndex = UpperBound(upcomingTrack, timeMs);
            var recentlySeen = upcomingIndex > 0 ? upcomingTrack[upcomingIndex - 1] : null;
            var continuesAcrossBoundary = recentlySeen is not null && timeMs - recentlySeen.TimeMs <= 3500 &&
                (upcomingIndex < upcomingTrack.Count && upcomingTrack[upcomingIndex].TimeMs - timeMs <= 3500 ||
                 replay.DeathTimes.TryGetValue(unit.NetId, out var imminentDeath) &&
                 imminentDeath > timeMs && imminentDeath - timeMs <= 3500);
            if (!continuesAcrossBoundary && nextUnits?.ContainsKey(unit.NetId) != true &&
                (!replay.DeathTimes.TryGetValue(unit.NetId, out var streamDeath) || streamDeath <= timeMs ||
                 (nextFrame is not null && streamDeath > nextFrame.TimeMs))) continue;
            var firstIndex = UpperBound(upcomingTrack, frame.TimeMs);
            var first = continuesAcrossBoundary ? recentlySeen : firstIndex < upcomingIndex ? upcomingTrack[firstIndex] : null;
            if (first is null) continue;
            visibleUnits.Add((unit with { X = first.X, Y = first.Y, Z = first.Z }, first.TimeMs));
        }
        var units = visibleUnits.Where(entry =>
            replay.InitiallyEmbarkedUntil.GetValueOrDefault(entry.Unit.NetId) <= timeMs &&
            (!replay.DeathTimes.TryGetValue(entry.Unit.NetId, out var death) || death > timeMs)).Select(entry =>
        {
            var unit = entry.Unit;
            if (replay.UnitIdentities.TryGetValue(unit.NetId, out var identity))
                unit = unit with { OptionIds = identity.OptionIds };
            replay.Positions.TryGetValue(unit.NetId, out var track);
            var index = track is null ? 0 : UpperBound(track, timeMs);
            var latest = index > 0 ? track![index - 1] : null;
            var before = latest is not null && latest.TimeMs >= entry.InitialTime - 3500
                ? latest : new ReplayPosition(entry.InitialTime, unit.X, unit.Y, unit.Z);
            var after = track is not null && index < track.Count ? track[index] : null;
            var category = getCategory?.Invoke(unit.UnitTypeId) ?? 0;
            var speedLimit = category == 6 ? 800 : category == 5 ? 150 : 75;
            if (nextFrame is not null && (after is null || after.TimeMs >= nextFrame.TimeMs))
            {
                var continuous = after is not null && latest is not null &&
                    latest.TimeMs >= nextFrame.TimeMs - 3500 && CanInterpolate(latest, after, speedLimit);
                if (!nextUnits!.TryGetValue(unit.NetId, out var next) &&
                    !(continuous && after!.TimeMs <= nextFrame.TimeMs + 3500))
                    after = null;
                else if (next is not null && after?.TimeMs != nextFrame.TimeMs && !continuous)
                    after = latest is not null && latest.TimeMs >= nextFrame.TimeMs - 3500
                        ? latest with { TimeMs = nextFrame.TimeMs }
                        : new ReplayPosition(nextFrame.TimeMs, next.X, next.Y, next.Z);
            }
            if (after is not null && !CanInterpolate(before, after, speedLimit))
            {
                // If the recording does not connect the two positions, break the
                // marker track briefly at the boundary instead of animating a jump.
                var dx = (double)after.X - before.X;
                var dz = (double)after.Z - before.Z;
                if (after.TimeMs - timeMs <= 180 && dx * dx + dz * dz > 22500)
                    return null;
                after = null;
            }
            var fraction = after is null ? 0f : (float)((double)(timeMs - before.TimeMs) / (after.TimeMs - before.TimeMs));
            return after is null ? unit with { X = before.X, Y = before.Y, Z = before.Z } : unit with
            {
                X = before.X + (after.X - before.X) * fraction,
                Y = before.Y + (after.Y - before.Y) * fraction,
                Z = before.Z + (after.Z - before.Z) * fraction
            };
        }).OfType<ReplayUnit>().ToArray();
        return new ReplayFrame(timeMs, units);
    }

    private static bool CanInterpolate(ReplayPosition before, ReplayPosition after, int speedLimit)
    {
        var gap = (after.TimeMs - before.TimeMs) / 1000d;
        var dx = (double)after.X - before.X;
        var dz = (double)after.Z - before.Z;
        var reach = speedLimit * Math.Max(gap, 1);
        return gap > 0 && dx * dx + dz * dz <= reach * reach;
    }

    private static int UpperBound(List<ReplayPosition> track, long time)
    {
        var first = 0;
        var last = track.Count;
        while (first < last)
        {
            var middle = first + (last - first) / 2;
            if (track[middle].TimeMs <= time) first = middle + 1;
            else last = middle;
        }
        return first;
    }
}
