using NAR.Core.Alerts;
using NAR.Core.Scheduling;
using Xunit;

namespace NAR.Core.Tests;

public class AlertTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 20, 0, 0, TimeSpan.FromHours(1));
    private static DateTimeOffset S(int s) => T0.AddSeconds(s);
    private static TimeSpan Min(double m) => TimeSpan.FromMinutes(m);
    private static AlertCondition C(string key = "moteur:1", AlertLevel level = AlertLevel.Critique, string detail = "x", int after = 30) =>
        new(key, level, "Panne", detail, TimeSpan.FromSeconds(after));

    [Fact]
    public void Une_coupure_breve_n_alerte_pas()
    {
        var t = new AlertTracker(Min(1));
        Assert.Empty(t.Update(S(0), [C()]).Opened);
        Assert.Empty(t.Update(S(10), [C()]).Opened);
        Assert.Empty(t.Update(S(20), []).Opened);
        Assert.Empty(t.Update(S(40), [C()]).Opened); // le compteur est reparti de zéro
    }

    [Fact]
    public void Une_seule_alerte_puis_une_seule_fin()
    {
        var t = new AlertTracker(Min(1));
        t.Update(S(0), [C()]);
        Assert.Single(t.Update(S(30), [C()]).Opened);
        Assert.Empty(t.Update(S(40), [C()]).Opened);
        Assert.Empty(t.Update(S(50), []).Closed);
        Assert.Empty(t.Update(S(60), [C()]).Opened); // revenu avant la fin du délai : même alerte
        Assert.Single(t.Update(S(130), []).Closed);
        Assert.Empty(t.Update(S(140), []).Closed);
    }

    [Fact]
    public void Aggravation_prevenue_et_detail_mis_a_jour()
    {
        var t = new AlertTracker(Min(1));
        t.Update(S(0), [C(level: AlertLevel.Avertissement, after: 0)]);
        Assert.Single(t.Update(S(10), [C(level: AlertLevel.Avertissement, detail: "y", after: 0)]).Changed);
        Assert.Single(t.Update(S(20), [C(after: 0)]).Opened);
        Assert.Empty(t.Update(S(30), [C(after: 0)]).Opened);
    }

    [Fact]
    public void Reprise_apres_redemarrage_sans_renvoi()
    {
        var t = new AlertTracker(Min(1));
        t.Resume([C()], S(0));
        Assert.Empty(t.Update(S(200), [], _ => true).Closed); // pas encore vérifié
        Assert.Empty(t.Update(S(210), [C()]).Opened);
        Assert.Single(t.Update(S(280), []).Closed);
    }

    [Fact]
    public void Trous_entre_et_apres_les_programmes()
    {
        var holes = ScheduleGuard.Holes([(T0 - Min(5), T0 + Min(30)), (T0 + Min(32), T0 + Min(60)), (T0 + Min(90), T0 + Min(120))], T0, T0 + Min(180), Min(10));
        Assert.Equal([(T0 + Min(60), T0 + Min(90)), (T0 + Min(120), T0 + Min(180))], holes.Select(h => (h.Start, h.End)));
        Assert.Single(ScheduleGuard.Holes([], T0, T0 + Min(60), Min(10)));
    }

    [Fact]
    public void Remplacant_jamais_trop_long_et_serie_d_abord()
    {
        var ranked = ScheduleGuard.Rank(
        [
            new(1, Min(95), true, false, false), // trop long
            new(2, Min(88), true, false, true),
            new(3, Min(80), true, false, false),
            new(4, Min(60), true, true, false),
            new(5, Min(20), true, true, false),
            new(6, Min(85), false, false, false),
        ], Min(90));
        Assert.Equal([4, 3, 2, 6, 5], ranked.Select(r => r.Id));
    }

    [Fact]
    public void Remplacant_reparti_autour_des_pubs()
    {
        var parts = ScheduleGuard.Split([Min(30), Min(60)], Min(60));
        Assert.Equal([(TimeSpan.Zero, Min(20)), (Min(20), Min(60))], parts);
    }
}
