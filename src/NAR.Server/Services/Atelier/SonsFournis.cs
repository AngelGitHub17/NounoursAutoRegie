using Microsoft.EntityFrameworkCore;
using NAR.Server.Data;

namespace NAR.Server.Services.Atelier;

/// <summary>
/// Sons livrés avec la régie, composés et synthétisés ici : aucun fichier à fournir, aucun droit à payer.
/// Ils passent par la même analyse de rythme que les sons envoyés.
/// </summary>
public static class SonsFournis
{
    public const string Jingle = "jingle", PubDebut = "pub-debut", PubFin = "pub-fin", Ident = "ident", Attente = "attente", BandeAnnonce = "bande-annonce";

    public static readonly (string Key, string Name)[] All =
    [
        (Jingle, "Fourni : jingle programme"),
        (PubDebut, "Fourni : entrée de pub"),
        (PubFin, "Fourni : sortie de pub"),
        (Ident, "Fourni : identité"),
        (BandeAnnonce, "Fourni : bande-annonce"),
        (Attente, "Fourni : attente (en boucle)"),
    ];

    private const int Rate = 48000;

    /// <summary>Crée les sons fournis qui manquent (premier démarrage, ou nouveautés d'une version).</summary>
    public static async Task EnsureAsync(IDbContextFactory<NarDbContext> dbFactory, AtelierService atelier, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var have = (await db.AtelierSounds.AsNoTracking().Where(s => s.Fourni != null).ToListAsync(ct))
            .Where(s => File.Exists(Path.Combine(atelier.SoundsDirectory, s.FileName))).Select(s => s.Fourni!).ToHashSet();
        foreach (var (key, name) in All)
        {
            if (have.Contains(key)) continue;
            byte[] wav = [];
            await ArrierePlan.RunAsync(() => wav = Wav(Compose(key)));
            using var stream = new MemoryStream(wav);
            await atelier.AddSoundAsync(stream, name + ".wav", ct, key);
        }
    }

    // ── Synthèse ────────────────────────────────────────────────────────────────────────────────

    private sealed class Mix(double seconds)
    {
        public readonly float[] L = new float[(int)(seconds * Rate)], R = new float[(int)(seconds * Rate)];
        public readonly float[] Send = new float[(int)(seconds * Rate)]; // vers la réverbération
        private readonly Random _noise = new(95);

        /// <param name="wave">Valeur du son à l'instant t depuis l'attaque.</param>
        public void Add(double at, double length, double gain, double pan, double send, Func<double, double> wave)
        {
            var start = (int)(at * Rate);
            var count = (int)(length * Rate);
            var (gl, gr) = (Math.Cos((pan + 1) * Math.PI / 4), Math.Sin((pan + 1) * Math.PI / 4));
            for (var i = 0; i < count && start + i < L.Length; i++)
            {
                if (start + i < 0) continue;
                var t = (double)i / Rate;
                // Attaque et fin adoucies : pas de clic.
                var edge = Math.Min(1, Math.Min(t / 0.002, (length - t) / 0.01));
                var v = wave(t) * gain * edge;
                L[start + i] += (float)(v * gl);
                R[start + i] += (float)(v * gr);
                Send[start + i] += (float)(v * send);
            }
        }

        public void Kick(double at, double g = 0.9) => Add(at, 0.35, g, 0, 0, t => Math.Sin(2 * Math.PI * (48 * t + 5.2 * (1 - Math.Exp(-t * 34)))) * Math.Exp(-t * 9));

        public void Snare(double at, double g = 0.5) => Add(at, 0.25, g, 0.05, 0.25, t =>
            (Noise() * 0.8 * Math.Exp(-t * 17)) + Math.Sin(2 * Math.PI * 190 * t) * 0.5 * Math.Exp(-t * 24));

        public void Hat(double at, double g = 0.13, double decay = 60)
        {
            double previous = 0;
            Add(at, Math.Min(0.4, 5 / decay), g, 0.3, 0.05, t => { var n = Noise(); var hp = n - previous; previous = n; return hp * Math.Exp(-t * decay); });
        }

        public void Crash(double at, double g = 0.3)
        {
            double previous = 0;
            Add(at, 2.6, g, -0.1, 0.4, t => { var n = Noise(); var hp = n - previous * 0.7; previous = n; return hp * Math.Exp(-t * 2.1); });
        }

        public void Bass(double at, double length, double freq, double g = 0.42)
        {
            double low = 0;
            Add(at, length, g, 0, 0, t =>
            {
                low += (Saw(freq, t) - low) * (0.03 + 0.10 * Math.Exp(-t * 12));
                return (low + 0.6 * Math.Sin(2 * Math.PI * freq * t)) * Math.Exp(-t * 1.5);
            });
        }

        /// <summary>Accord cuivré : plusieurs dents de scie légèrement désaccordées, filtre qui se referme.</summary>
        public void Brass(double at, double length, double[] notes, double g = 0.30, double close = 5)
        {
            foreach (var side in new[] { -1, 1 })
            {
                double a = 0, b = 0;
                Add(at, length, g / Math.Sqrt(notes.Length), side * 0.6, 0.35, t =>
                {
                    double v = 0;
                    foreach (var f in notes) v += Saw(f * (1 + side * 0.0028), t) + 0.7 * Saw(f * (1 - side * 0.0017), t + 0.13);
                    var k = 0.05 + 0.42 * Math.Exp(-t * close);
                    a += (v - a) * k;
                    b += (a - b) * k;
                    return b * Math.Min(1, t / 0.012) * Math.Exp(-t * (0.9 + close * 0.12));
                });
            }
        }

        public void Bell(double at, double freq, double g = 0.2, double pan = 0, double decay = 2.6) => Add(at, 5 / decay, g, pan, 0.6, t =>
            Math.Sin(2 * Math.PI * freq * t + 1.6 * Math.Exp(-t * 5) * Math.Sin(2 * Math.PI * freq * 2.756 * t)) * Math.Exp(-t * decay));

        public void Pad(double at, double length, double[] notes, double g = 0.12)
        {
            foreach (var side in new[] { -1, 1 })
            {
                double low = 0;
                Add(at, length, g / Math.Sqrt(notes.Length), side * 0.7, 0.5, t =>
                {
                    double v = 0;
                    foreach (var f in notes) v += Saw(f * (1 + side * 0.003), t) + Saw(f * (1 - side * 0.002) / 2, t);
                    low += (v - low) * 0.035;
                    return low * Math.Min(1, t / 0.35) * Math.Min(1, (length - t) / 0.45);
                });
            }
        }

        private double Noise() => _noise.NextDouble() * 2 - 1;
        private static double Saw(double f, double t) { var p = f * t; return 2 * (p - Math.Floor(p + 0.5)); }

        /// <summary>Réverbération (peignes puis passe-tout), saturation douce, niveau ramené à -1 dB.</summary>
        public void Finish()
        {
            foreach (var (output, spread) in new[] { (L, 0), (R, 29) })
            {
                var wet = new float[output.Length];
                foreach (var d in new[] { 1687, 1601, 2053, 2251 })
                {
                    var line = new float[d + spread];
                    float lp = 0;
                    for (int i = 0, p = 0; i < wet.Length; i++, p = (p + 1) % line.Length)
                    {
                        var y = line[p];
                        lp += (y - lp) * 0.55f;
                        line[p] = Send[i] + lp * 0.80f;
                        wet[i] += y * 0.25f;
                    }
                }
                foreach (var d in new[] { 347, 113 })
                {
                    var line = new float[d + spread];
                    for (int i = 0, p = 0; i < wet.Length; i++, p = (p + 1) % line.Length)
                    {
                        var y = line[p] - 0.6f * wet[i];
                        line[p] = wet[i] + 0.6f * y;
                        wet[i] = y;
                    }
                }
                for (var i = 0; i < output.Length; i++) output[i] = MathF.Tanh((output[i] + wet[i] * 0.8f) * 1.15f);
            }
            var peak = Math.Max(L.Max(MathF.Abs), R.Max(MathF.Abs));
            var gain = peak > 0 ? 0.89f / peak : 1;
            for (var i = 0; i < L.Length; i++) (L[i], R[i]) = (L[i] * gain, R[i] * gain);
        }
    }

    /// <summary>Fréquence d'une note MIDI (60 = do central).</summary>
    private static double N(int midi) => 440 * Math.Pow(2, (midi - 69) / 12.0);
    private static double[] Chord(params int[] midi) => midi.Select(N).ToArray();

    private static readonly double[] Do = Chord(60, 64, 67, 72), Fa = Chord(60, 65, 69, 72), Sol = Chord(59, 62, 67, 74), Lam = Chord(60, 64, 69, 76),
        Final = Chord(48, 60, 64, 67, 74, 79);

    private static Mix Compose(string key)
    {
        const double b = 0.5; // 120 BPM
        Mix m;
        void Groove(double from, int beats, double[][] chords, int[] roots, double power = 1)
        {
            for (var i = 0; i < beats; i++)
            {
                var t = from + i * b;
                m.Kick(t, 0.85 * power);
                if (i % 2 == 1) m.Snare(t, 0.45 * power);
                m.Hat(t, 0.10 * power);
                m.Hat(t + b / 2, 0.16 * power);
                var bar = i / 2 % chords.Length;
                m.Bass(t, b * 0.9, N(roots[bar]), 0.40);
                m.Bass(t + b * 0.75, b * 0.24, N(roots[bar] + 12), 0.22);
                if (i % 2 == 0) m.Brass(t, b * 0.8, chords[bar], 0.30 * power);
                else m.Brass(t + b / 2, b * 0.45, chords[bar], 0.22 * power, 9);
            }
        }
        void Hit(double t, double[] chord, double ring = 2.8)
        {
            m.Kick(t, 1);
            m.Snare(t, 0.4);
            m.Crash(t);
            m.Bass(t, ring, N(36), 0.45);
            m.Brass(t, ring, chord, 0.42, 1.6);
        }
        switch (key)
        {
            case PubDebut: // monte, puis frappe
                m = new Mix(3.6);
                foreach (var (t, n) in new[] { (0.0, 67), (0.25, 72), (0.5, 76), (0.75, 79) }) { m.Bell(t, N(n), 0.26, -0.3 + t); m.Hat(t, 0.15); }
                m.Kick(0); m.Kick(0.5);
                m.Brass(1.0, 0.3, Fa, 0.34); m.Kick(1.0); m.Brass(1.25, 0.2, Sol, 0.34); m.Snare(1.25);
                Hit(1.5, Do, 2.0);
                m.Bell(1.5, N(84), 0.2);
                break;
            case PubFin: // redescend, puis se pose
                m = new Mix(3.6);
                foreach (var (t, n) in new[] { (0.0, 84), (0.25, 79), (0.5, 76), (0.75, 72) }) { m.Bell(t, N(n), 0.26, 0.3 - t); m.Hat(t, 0.15); }
                m.Kick(0); m.Kick(0.5);
                m.Brass(1.0, 0.3, Sol, 0.34); m.Kick(1.0); m.Brass(1.25, 0.2, Fa, 0.34); m.Snare(1.25);
                Hit(1.5, Final, 2.0);
                break;
            case Ident: // quatre notes de cloche sur une nappe
                m = new Mix(5.5);
                m.Pad(0, 5.2, Chord(60, 67, 74), 0.16);
                foreach (var (t, n) in new[] { (0.0, 72), (0.5, 79), (1.0, 76), (1.5, 84) }) { m.Bell(t, N(n), 0.34, t - 0.75); m.Kick(t, 0.4); }
                Hit(2.0, Final, 3.2);
                m.Bell(2.0, N(91), 0.22);
                break;
            case BandeAnnonce: // 24 s de montée, un silence, le coup final
                m = new Mix(30);
                m.Pad(0, 8.2, Lam, 0.13);
                for (var i = 0; i < 16; i++) { m.Kick(i * b, 0.5); if (i >= 8) m.Hat(i * b + b / 2, 0.12); m.Bell(i * b, N(new[] { 69, 76, 72, 76 }[i % 4]), 0.14, i % 2 - 0.5); }
                Groove(8, 32, [Lam, Fa, Do, Sol], [33, 29, 36, 31]);
                for (var i = 0; i < 8; i++) m.Snare(23 + i * b / 4, 0.12 + i * 0.05);
                m.Crash(8); m.Crash(16, 0.22);
                m.Pad(16, 8, Lam, 0.10);
                Hit(24.5, Chord(45, 57, 60, 64, 69), 1.4);
                Hit(26.0, Final, 3.8);
                m.Bell(26, N(84), 0.2);
                break;
            case Attente: // calme, 32 s exactement : se boucle sur la mesure
                m = new Mix(32);
                double[][] cycle = [Do, Lam, Fa, Sol];
                int[][] arp = [[60, 64, 67, 72], [57, 60, 64, 69], [53, 57, 60, 65], [55, 59, 62, 67]];
                for (var bar = 0; bar < 16; bar++)
                {
                    var t = bar * 4 * b;
                    m.Pad(t, Math.Min(4 * b + 0.3, 32 - t), cycle[bar % 4], 0.13);
                    m.Bass(t, 1.6, N(arp[bar % 4][0] - 24), 0.26);
                    for (var i = 0; i < 8; i++) m.Bell(t + i * b / 2, N(arp[bar % 4][i % 4] + 12), 0.10, i % 2 * 0.8 - 0.4, 5);
                    m.Kick(t, 0.35); m.Kick(t + 2 * b, 0.35); m.Hat(t + b, 0.07); m.Hat(t + 3 * b, 0.07);
                }
                break;
            default: // jingle programme : deux mesures puis un accord qui résonne (le titre tombe dessus)
                m = new Mix(7);
                Groove(0, 8, [Do, Fa, Lam, Sol], [36, 41, 33, 31]);
                foreach (var (t, n) in new[] { (0.0, 72), (1.0, 77), (2.0, 76), (3.0, 74), (3.5, 79) }) m.Bell(t, N(n), 0.18, 0.2);
                Hit(4, Final);
                m.Bell(4, N(84), 0.22);
                break;
        }
        m.Finish();
        return m;
    }

    private static byte[] Wav(Mix m)
    {
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        var bytes = m.L.Length * 4;
        w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)2); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
        w.Write("data"u8); w.Write(bytes);
        for (var i = 0; i < m.L.Length; i++) { w.Write((short)(m.L[i] * 32767)); w.Write((short)(m.R[i] * 32767)); }
        w.Flush();
        return memory.ToArray();
    }
}
