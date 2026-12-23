namespace NAR.Core.Alerts;

public enum AlertLevel
{
    Info,
    Avertissement,
    Critique,
}

/// <summary>Un problème constaté à cet instant.</summary>
/// <param name="Key">Identifie le problème d'un relevé à l'autre (« moteur:3 »).</param>
/// <param name="After">Durée pendant laquelle il doit persister avant d'alerter.</param>
public sealed record AlertCondition(string Key, AlertLevel Level, string Title, string Detail, TimeSpan After, int? ChannelId = null);

/// <summary>
/// Transforme des relevés répétés en alertes : une seule par problème, après un délai (une coupure de
/// deux secondes ne réveille personne), et une fin seulement quand le problème a vraiment disparu.
/// </summary>
public sealed class AlertTracker(TimeSpan clearAfter)
{
    private sealed class State
    {
        public DateTimeOffset FirstSeen, LastSeen;
        public bool Open;
        public AlertLevel Level;
        public required AlertCondition Last;
    }

    private readonly Dictionary<string, State> _states = new();

    /// <summary>Alertes ouvertes avant un redémarrage : reprises sans être renvoyées.</summary>
    public void Resume(IEnumerable<AlertCondition> open, DateTimeOffset now)
    {
        foreach (var c in open) _states[c.Key] = new State { FirstSeen = now, LastSeen = now, Open = true, Level = c.Level, Last = c };
    }

    /// <param name="unknown">Clés qu'on ne sait pas encore évaluer (vérification pas terminée) : laissées telles quelles.</param>
    public (List<AlertCondition> Opened, List<AlertCondition> Closed, List<AlertCondition> Changed) Update(
        DateTimeOffset now, IEnumerable<AlertCondition> conditions, Func<string, bool>? unknown = null)
    {
        var (opened, closed, changed) = (new List<AlertCondition>(), new List<AlertCondition>(), new List<AlertCondition>());
        var seen = new HashSet<string>();
        foreach (var c in conditions)
        {
            if (!seen.Add(c.Key)) continue;
            if (!_states.TryGetValue(c.Key, out var s)) _states[c.Key] = s = new State { FirstSeen = now, Last = c };
            var before = s.Last;
            (s.LastSeen, s.Last) = (now, c);
            if (!s.Open)
            {
                if (now - s.FirstSeen < c.After) continue;
                (s.Open, s.Level) = (true, c.Level);
                opened.Add(c);
            }
            else if (c.Level > s.Level) // le problème s'aggrave : on prévient à nouveau
            {
                s.Level = c.Level;
                opened.Add(c);
            }
            else if (before.Detail != c.Detail || before.Title != c.Title) changed.Add(c);
        }
        foreach (var (key, s) in _states.Where(s => !seen.Contains(s.Key)).ToList())
        {
            if (unknown?.Invoke(key) == true) { s.LastSeen = now; continue; }
            if (!s.Open) { _states.Remove(key); continue; }
            if (now - s.LastSeen < clearAfter) continue;
            _states.Remove(key);
            closed.Add(s.Last);
        }
        return (opened, closed, changed);
    }
}
