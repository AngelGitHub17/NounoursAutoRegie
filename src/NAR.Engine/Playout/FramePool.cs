using System.Collections.Concurrent;

namespace NAR.Engine.Playout;

/// <summary>
/// Tampons d'images et de son réutilisés. Le surplus d'une pointe (deux films et le bouche-trou chargés
/// en même temps) est rendu au système au lieu d'être gardé jusqu'au prochain redémarrage.
/// </summary>
internal static class FramePool
{
    public static readonly Pool Shared = new();

    internal sealed class Pool
    {
        private const int Large = 256 * 1024;
        private sealed class Bucket { public readonly ConcurrentBag<byte[]> Items = new(); public int Count; }
        private readonly ConcurrentDictionary<int, Bucket> _buckets = new();
        private int _dropped;

        /// <summary>Mémoire gardée en réserve, au plus (en images 1080p : une cinquantaine).</summary>
        private const long Keep = 160L * 1024 * 1024;

        private static int SizeOf(int length)
        {
            // Images : taille exacte (toujours la même). Son : arrondi à 1 Ko, sa taille varie d'une image à l'autre.
            return length >= Large ? length : (Math.Max(1, length) + 1023) / 1024 * 1024;
        }

        public byte[] Rent(int length)
        {
            var size = SizeOf(length);
            if (_buckets.TryGetValue(size, out var b) && b.Items.TryTake(out var array))
            {
                Interlocked.Decrement(ref b.Count);
                return array;
            }
            return GC.AllocateUninitializedArray<byte>(size);
        }

        public void Return(byte[] array)
        {
            var bucket = _buckets.GetOrAdd(array.Length, _ => new Bucket());
            var limit = array.Length >= Large ? Math.Max(8, Keep / array.Length) : 128;
            if (Volatile.Read(ref bucket.Count) < limit)
            {
                Interlocked.Increment(ref bucket.Count);
                bucket.Items.Add(array);
            }
            // Les gros tableaux abandonnés ne sont repris par .NET que très tard : on l'y aide, en tâche de fond.
            else if (array.Length >= Large && Interlocked.Increment(ref _dropped) >= 48)
            {
                Interlocked.Exchange(ref _dropped, 0);
                _ = Task.Run(() => GC.Collect(2, GCCollectionMode.Forced, blocking: false));
            }
        }
    }
}
