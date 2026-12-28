using System.Text;

namespace NAR.Core.Text;

/// <summary>
/// Retrait des accents fait à la main : l'application tourne sans données de langue (InvariantGlobalization),
/// où la décomposition Unicode de .NET laisse « é » tel quel.
/// </summary>
public static class Accents
{
    private const string From = "àáâãäåāăąçćĉċčďèéêëēĕėęěĝğġģĥìíîïĩīĭįıĵķĺļľñńņňòóôõöøōŏőŕŗřśŝşšţťùúûüũūŭůűųŵýÿŷźżžÀÁÂÃÄÅĀĂĄÇĆĈĊČĎÈÉÊËĒĔĖĘĚĜĞĠĢĤÌÍÎÏĨĪĬĮİĴĶĹĻĽÑŃŅŇÒÓÔÕÖØŌŎŐŔŖŘŚŜŞŠŢŤÙÚÛÜŨŪŬŮŰŲŴÝŸŶŹŻŽ";
    private const string To = "aaaaaaaaacccccdeeeeeeeeegggghiiiiiiiiijklllnnnnooooooooorrrssssttuuuuuuuuuuwyyyzzzAAAAAAAAACCCCCDEEEEEEEEEGGGGHIIIIIIIIIJKLLLNNNNOOOOOOOOORRRSSSSTTUUUUUUUUUUWYYYZZZ";

    private static readonly Dictionary<char, char> Map = From.Zip(To).ToDictionary(p => p.First, p => p.Second);

    public static string Strip(string text)
    {
        var sb = new StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            if (Map.TryGetValue(c, out var plain)) sb.Append(plain);
            else if (c is >= '\u0300' and <= '\u036F') continue; // accent séparé (noms de fichiers venus d'un Mac)
            else
                switch (c)
                {
                    case 'œ': sb.Append("oe"); break;
                    case 'Œ': sb.Append("OE"); break;
                    case 'æ': sb.Append("ae"); break;
                    case 'Æ': sb.Append("AE"); break;
                    case 'ß': sb.Append("ss"); break;
                    default: sb.Append(c); break;
                }
        }
        return sb.ToString();
    }
}
