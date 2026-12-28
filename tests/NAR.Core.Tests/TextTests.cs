using NAR.Core.Text;
using Xunit;

namespace NAR.Core.Tests;

public class TextTests
{
    [Theory]
    [InlineData("L'Été à Nîmes : Œuvre n°1", "L'Ete a Nimes : OEuvre n°1")]
    [InlineData("e\u0301te\u0301", "ete")]
    [InlineData("ÇA ALORS, Ÿ", "CA ALORS, Y")]
    public void Accents_retires(string text, string expected) => Assert.Equal(expected, Accents.Strip(text));

    [Fact]
    public void Titre_court_sur_une_ligne()
    {
        var (lines, scale) = TextLayout.Fit("LE GRAND FILM", 30, s => s.Length);
        Assert.Equal(["LE GRAND FILM"], lines);
        Assert.Equal(1, scale);
    }

    [Fact]
    public void Titre_long_sur_plusieurs_lignes_sans_perdre_un_mot()
    {
        const string title = "UNE TRÈS TRÈS LONGUE ÉMISSION AVEC UN TITRE QUI N'EN FINIT VRAIMENT PAS";
        var (lines, scale) = TextLayout.Fit(title, 30, s => s.Length);
        Assert.Equal(2, lines.Length);
        Assert.Equal(title, string.Join(' ', lines));
        Assert.All(lines, l => Assert.True(l.Length * scale <= 30.001));
        Assert.True(scale > 0.6);
    }

    [Fact]
    public void Guillemets_et_ponctuation_restent_avec_leur_mot()
    {
        var (lines, _) = TextLayout.Fit("NOËL CHEZ LES NOUNOURS « SPÉCIAL » ŒUF : LA SUITE !", 20, s => s.Length);
        Assert.All(lines, l => Assert.False(l.EndsWith('«') || l[0] is '»' or ':' or '!'));
    }

    [Fact]
    public void Mot_unique_trop_long_reduit()
    {
        var (lines, scale) = TextLayout.Fit(new string('A', 60), 30, s => s.Length);
        Assert.Single(lines);
        Assert.Equal(0.5, scale, 3);
    }
}
