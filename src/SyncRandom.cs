using System;

namespace ShadowrunCoop
{
    /// <summary>
    /// Deterministic RNG for gameplay rolls. The patcher redirects UnityEngine.Random calls inside gameplay classes
    /// (GameEffect, StatsUtil, ShadowrunAI, ...) here. While no co-op session is connected it just forwards to Unity,
    /// so single player behaves exactly as before. While connected, both machines reseed it from the same per-command id.
    /// </summary>
    public static class SyncRandom
    {
        static uint s = 2463534242u;
        public static uint State { get { return s; } }

        public static void Reseed(int seed)
        {
            uint x = unchecked((uint)seed * 2654435761u + 0x9E3779B9u);
            s = x == 0 ? 1u : x;
            for (int i = 0; i < 4; i++) Next();
        }

        static uint Next()
        {
            uint x = s;
            x ^= x << 13; x ^= x >> 17; x ^= x << 5;
            s = x;
            return x;
        }

        // Called from patched game code: names must match what the patcher looks up.
        public static float Value()
        {
            if (!Sync.Active) return UnityEngine.Random.value;
            return (Next() & 0xFFFFFFu) / 16777216f;
        }

        public static float Range(float a, float b)
        {
            if (!Sync.Active) return UnityEngine.Random.Range(a, b);
            return a + Value() * (b - a);
        }

        public static int Range(int a, int b)
        {
            if (!Sync.Active) return UnityEngine.Random.Range(a, b);
            if (b <= a) return a;
            return a + (int)(Next() % (uint)(b - a));
        }
    }
}
