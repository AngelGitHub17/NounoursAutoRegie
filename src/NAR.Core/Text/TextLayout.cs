namespace NAR.Core.Text;

/// <summary>Répartition d'un titre sur plusieurs lignes, la plus large possible étant la plus courte possible.</summary>
public static class TextLayout
{
    /// <param name="width">Largeur d'un texte à la taille de base.</param>
    /// <returns>Lignes et facteur à appliquer à la taille de base (1 = pleine taille).</returns>
    public static (string[] Lines, double Scale) Fit(string text, double maxWidth, Func<string, double> width, int maxLines = 3, double lineShrink = 0.82)
    {
        var words = Glue(text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (words.Length == 0) return ([], 1);
        (string[] Lines, double Scale) best = ([], 0);
        for (var n = 1; n <= Math.Min(maxLines, words.Length); n++)
        {
            var lines = Balance(words, n, width);
            var widest = lines.Max(width);
            var scale = Math.Min(Math.Pow(lineShrink, n - 1), widest <= 0 ? 1 : maxWidth / widest);
            // Une ligne de plus seulement si le texte y gagne nettement.
            if (scale > best.Scale * 1.12) best = (lines, scale);
        }
        return best;
    }

    /// <summary>À la française : pas de ligne qui finit par « ni qui commence par » : ; ! ? %.</summary>
    private static string[] Glue(string[] words)
    {
        var list = new List<string>();
        foreach (var w in words)
        {
            var closes = w[0] is '»' or ':' or ';' or '!' or '?' or '%' or '–' or '·';
            if (list.Count > 0 && (closes || list[^1][^1] is '«')) list[^1] += " " + w;
            else list.Add(w);
        }
        return list.ToArray();
    }

    private static string[] Balance(string[] words, int count, Func<string, double> width)
    {
        if (count == 1) return [string.Join(' ', words)];
        string[]? best = null;
        var bestWidth = double.MaxValue;
        for (var first = 1; first <= words.Length - count + 1; first++)
        {
            var head = string.Join(' ', words[..first]);
            var w = width(head);
            if (w >= bestWidth) break; // la première ligne ne fait que grandir
            var rest = Balance(words[first..], count - 1, width);
            var widest = Math.Max(w, rest.Max(width));
            if (widest < bestWidth) (best, bestWidth) = ([head, .. rest], widest);
        }
        return best ?? [string.Join(' ', words)];
    }
}
