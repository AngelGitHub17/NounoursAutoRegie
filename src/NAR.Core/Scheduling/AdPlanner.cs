namespace NAR.Core.Scheduling;

/// <summary>Un spot qui peut passer dans l'écran pub à composer.</summary>
/// <param name="Id">Identifiant du spot.</param>
/// <param name="Campaign">Campagne (null = spot libre, sert à compléter).</param>
/// <param name="Advertiser">Annonceur : jamais deux fois de suite dans un écran.</param>
/// <param name="Weight">Priorité de la campagne (1 à 3).</param>
/// <param name="Aired">Passages du spot déjà comptés (le moins passé est préféré).</param>
public sealed record AdSpot(int Id, TimeSpan Duration, int? Campaign = null, string? Advertiser = null, int Weight = 1, int Aired = 0);

/// <summary>Où en est une campagne au moment de l'écran pub.</summary>
/// <param name="Quota">Passages voulus dans la journée (null = sans limite).</param>
/// <param name="AiredToday">Passages déjà faits ou prévus ce jour-là.</param>
/// <param name="DayFraction">Part de la tranche horaire déjà écoulée (0 à 1) : étale les passages.</param>
/// <param name="RemainingTotal">Passages restants sur l'objectif total (null = pas d'objectif).</param>
public sealed record AdPace(int? Quota, int AiredToday, double DayFraction, int? RemainingTotal = null)
{
    /// <summary>Passages encore permis maintenant sans épuiser la journée d'avance.</summary>
    public int AllowedNow
    {
        get
        {
            var allowed = int.MaxValue;
            if (Quota is { } q)
                allowed = Math.Min(q, (int)Math.Floor(q * Math.Clamp(DayFraction, 0, 1)) + 1) - AiredToday;
            if (RemainingTotal is { } r) allowed = Math.Min(allowed, r);
            return Math.Max(0, allowed);
        }
    }

    /// <summary>Retard sur le rythme voulu (0 = à jour, 1 = rien n'est encore passé).</summary>
    public double Need => Quota is { } q && q > 0 ? Math.Clamp(1 - (double)AiredToday / q, 0, 1) : 1.0 / (1 + AiredToday);
}

/// <summary>
/// Compose un écran pub : d'abord les campagnes en retard sur leur nombre de passages, en tenant
/// compte de leur priorité, puis les spots libres pour compléter. Jamais deux fois le même spot dans
/// un écran, ni deux spots du même annonceur à la suite.
/// </summary>
public static class AdPlanner
{
    public static List<AdSpot> Compose(IReadOnlyList<AdSpot> spots, IReadOnlyDictionary<int, AdPace> paces, TimeSpan target, Random random)
    {
        var result = new List<AdSpot>();
        var total = TimeSpan.Zero;
        var used = new HashSet<int>();
        var perCampaign = new Dictionary<int, int>();
        while (total < target * 0.9)
        {
            var last = result.Count > 0 ? result[^1] : null;
            var room = target * 1.1 - total;
            var best = spots
                .Where(s => s.Duration > TimeSpan.Zero && s.Duration <= room && !used.Contains(s.Id))
                .Where(s => last is null || s.Advertiser is null || !string.Equals(s.Advertiser, last.Advertiser, StringComparison.OrdinalIgnoreCase))
                .Where(s => s.Campaign is not { } c || (paces.TryGetValue(c, out var p) && p.AllowedNow > perCampaign.GetValueOrDefault(c)))
                .Select(s => (Spot: s, Score: Score(s), Tie: random.NextDouble()))
                .OrderByDescending(x => x.Score).ThenBy(x => x.Spot.Aired).ThenBy(x => x.Tie)
                .Select(x => x.Spot).FirstOrDefault();
            if (best is null) break;
            result.Add(best);
            used.Add(best.Id);
            total += best.Duration;
            if (best.Campaign is { } campaign) perCampaign[campaign] = perCampaign.GetValueOrDefault(campaign) + 1;
        }
        return result;

        // Une campagne passe toujours avant un spot libre ; déjà servie dans l'écran, elle laisse sa place aux autres.
        double Score(AdSpot s) => s.Campaign is { } c
            ? 1 + s.Weight * paces[c].Need / (1 + 3 * perCampaign.GetValueOrDefault(c))
            : 0;
    }
}

/// <summary>Emplacement des coupures pub dans un programme.</summary>
public static class BreakPlanner
{
    /// <summary>
    /// Moments visés, répartis régulièrement. <paramref name="every"/> nul = une seule coupure au milieu.
    /// Rien si le programme est plus court que <paramref name="minimum"/>.
    /// </summary>
    public static List<TimeSpan> Targets(TimeSpan duration, TimeSpan every, TimeSpan minimum)
    {
        if (duration < minimum || duration < TimeSpan.FromMinutes(10)) return [];
        var count = every <= TimeSpan.Zero ? 1 : Math.Clamp((int)Math.Round(duration / every) - 1, 1, 8);
        return Enumerable.Range(1, count).Select(k => TimeSpan.FromSeconds(Math.Round(duration.TotalSeconds * k / (count + 1)))).ToList();
    }

    /// <summary>
    /// Meilleur moment autour de la cible : un noir accompagné d'un silence, sinon un noir, sinon un
    /// changement de plan dans un silence, sinon un silence, sinon un changement de plan proche.
    /// </summary>
    public static double? Best(double target, IReadOnlyList<(double Start, double End)> blacks,
        IReadOnlyList<(double Start, double End)> silences, IReadOnlyList<double> scenes)
    {
        bool Silent(double t) => silences.Any(s => t >= s.Start - 0.1 && t <= s.End + 0.1);
        double Mid((double Start, double End) r) => (r.Start + r.End) / 2;
        double? Nearest(IEnumerable<double> times)
        {
            var list = times.ToList();
            return list.Count == 0 ? null : list.MinBy(t => Math.Abs(t - target));
        }
        return Nearest(blacks.Select(Mid).Where(Silent))
            ?? Nearest(blacks.Select(Mid))
            ?? Nearest(scenes.Where(Silent))
            ?? Nearest(silences.Select(Mid))
            ?? Nearest(scenes.Where(t => Math.Abs(t - target) <= 30));
    }
}
