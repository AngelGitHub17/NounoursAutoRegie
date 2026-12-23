using NAR.Core.Scheduling;

namespace NAR.Core.Tests;

public class AdPlannerTests
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);
    private static readonly Dictionary<int, AdPace> None = new();

    [Fact]
    public void Les_campagnes_passent_avant_les_spots_libres_et_remplissent_la_duree()
    {
        var spots = Enumerable.Range(1, 10).Select(i => new AdSpot(i, S(20))).Append(new AdSpot(99, S(30), Campaign: 1, Advertiser: "A")).ToList();
        var r = AdPlanner.Compose(spots, new Dictionary<int, AdPace> { [1] = new(5, 0, 0.5) }, S(120), new Random(1));
        Assert.Equal(99, r[0].Id);
        Assert.InRange(r.Sum(x => x.Duration.TotalSeconds), 108, 132);
        Assert.Equal(r.Count, r.Select(x => x.Id).Distinct().Count());
    }

    [Fact]
    public void Quota_du_jour_atteint_la_campagne_ne_passe_plus()
    {
        var spots = new List<AdSpot> { new(1, S(30), 1), new(2, S(30)) };
        var r = AdPlanner.Compose(spots, new Dictionary<int, AdPace> { [1] = new(3, 3, 1) }, S(60), new Random(1));
        Assert.Equal([2], r.Select(x => x.Id));
    }

    [Fact]
    public void Les_passages_sont_etales_sur_la_tranche()
    {
        Assert.Equal(1, new AdPace(4, 0, 0).AllowedNow);
        Assert.Equal(0, new AdPace(4, 1, 0.1).AllowedNow);
        Assert.Equal(2, new AdPace(4, 1, 0.5).AllowedNow);
        Assert.Equal(3, new AdPace(4, 1, 1).AllowedNow);
        Assert.Equal(1, new AdPace(null, 7, 1, RemainingTotal: 1).AllowedNow);
    }

    [Fact]
    public void Un_quota_est_tenu_sur_une_journee_d_ecrans_reguliers()
    {
        var spots = new List<AdSpot> { new(1, S(30), 1, "A"), new(2, S(30), 2, "B"), new(3, S(30)), new(4, S(30)) };
        var aired = new Dictionary<int, int> { [1] = 0, [2] = 0 };
        for (var h = 0; h < 24; h++)
        {
            var paces = new Dictionary<int, AdPace> { [1] = new(6, aired[1], h / 24.0), [2] = new(12, aired[2], h / 24.0) };
            foreach (var s in AdPlanner.Compose(spots, paces, S(90), new Random(h)))
                if (s.Campaign is { } c) aired[c]++;
        }
        Assert.Equal(6, aired[1]);
        Assert.Equal(12, aired[2]);
    }

    [Fact]
    public void Jamais_deux_spots_du_meme_annonceur_a_la_suite()
    {
        var spots = new List<AdSpot> { new(1, S(20), 1, "A"), new(2, S(20), 1, "a"), new(3, S(20), 1, "A"), new(4, S(20)), new(5, S(20)) };
        var r = AdPlanner.Compose(spots, new Dictionary<int, AdPace> { [1] = new(null, 0, 1) }, S(100), new Random(3));
        for (var i = 1; i < r.Count; i++)
            Assert.False(r[i].Advertiser is { } a && a.Equals(r[i - 1].Advertiser, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Aucun_spot_assez_court_donne_un_ecran_vide() =>
        Assert.Empty(AdPlanner.Compose([new AdSpot(1, S(300))], None, S(60), new Random(1)));

    [Fact]
    public void Coupures_reparties_et_absentes_des_programmes_courts()
    {
        Assert.Empty(BreakPlanner.Targets(TimeSpan.FromMinutes(40), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)));
        Assert.Equal([TimeSpan.FromMinutes(45)], BreakPlanner.Targets(TimeSpan.FromMinutes(90), TimeSpan.Zero, TimeSpan.FromMinutes(60)));
        Assert.Equal([TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)], BreakPlanner.Targets(TimeSpan.FromMinutes(90), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(60)));
    }

    [Fact]
    public void Un_noir_silencieux_est_prefere_a_un_noir_plus_proche()
    {
        Assert.Equal(120.5, BreakPlanner.Best(100, [(101, 102), (120, 121)], [(119, 122)], [100]));
        Assert.Equal(101.5, BreakPlanner.Best(100, [(101, 102)], [], [100]));
        Assert.Equal(90, BreakPlanner.Best(100, [], [(89, 91)], [90, 100]));
        Assert.Null(BreakPlanner.Best(100, [], [], [190]));
    }
}
