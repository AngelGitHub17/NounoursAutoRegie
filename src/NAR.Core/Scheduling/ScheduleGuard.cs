namespace NAR.Core.Scheduling;

public sealed record ScheduleHole(DateTimeOffset Start, DateTimeOffset End)
{
    public TimeSpan Duration => End - Start;
}

public sealed record ReplacementCandidate(int Id, TimeSpan Duration, bool SameKind, bool SameSeriesEarlier, bool AlreadyPlanned);

/// <summary>Contrôles du conducteur à venir : trous, et choix d'un programme de remplacement.</summary>
public static class ScheduleGuard
{
    /// <summary>Trous d'au moins <paramref name="min"/> entre maintenant et <paramref name="until"/>.</summary>
    public static List<ScheduleHole> Holes(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> items, DateTimeOffset now, DateTimeOffset until, TimeSpan min)
    {
        var holes = new List<ScheduleHole>();
        var cursor = now;
        foreach (var (start, end) in items.Where(i => i.End > now && i.Start < until).OrderBy(i => i.Start))
        {
            if (start - cursor >= min) holes.Add(new ScheduleHole(cursor, start));
            if (end > cursor) cursor = end;
        }
        if (until - cursor >= min) holes.Add(new ScheduleHole(cursor, until));
        return holes;
    }

    /// <summary>
    /// Remplaçants possibles, du meilleur au moins bon : jamais plus longs que la place à combler, déjà
    /// vus de la même série d'abord, puis même type et pas déjà prévus, puis la durée la plus proche.
    /// </summary>
    public static List<ReplacementCandidate> Rank(IEnumerable<ReplacementCandidate> candidates, TimeSpan room)
    {
        var fits = candidates.Where(c => c.Duration <= room && c.Duration >= TimeSpan.FromSeconds(30)).ToList();
        return fits
            .OrderByDescending(c => c.Duration >= room / 2)
            .ThenByDescending(c => c.SameSeriesEarlier)
            .ThenByDescending(c => c.SameKind)
            .ThenBy(c => c.AlreadyPlanned)
            .ThenByDescending(c => c.Duration)
            .ToList();
    }

    /// <summary>
    /// Répartit un remplaçant sur les morceaux d'un programme coupé par des pubs, dans les mêmes proportions :
    /// les écrans pub restent à leur place.
    /// </summary>
    public static List<(TimeSpan In, TimeSpan Out)> Split(IReadOnlyList<TimeSpan> parts, TimeSpan duration)
    {
        var total = parts.Aggregate(TimeSpan.Zero, (t, p) => t + p);
        var result = new List<(TimeSpan, TimeSpan)>();
        if (parts.Count == 0 || total <= TimeSpan.Zero) return result;
        var (done, from) = (TimeSpan.Zero, TimeSpan.Zero);
        for (var i = 0; i < parts.Count; i++)
        {
            done += parts[i];
            var to = i == parts.Count - 1 ? duration : TimeSpan.FromSeconds(Math.Round(duration.TotalSeconds * (done / total)));
            result.Add((from, to));
            from = to;
        }
        return result;
    }
}
