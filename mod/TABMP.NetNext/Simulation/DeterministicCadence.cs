using System;

namespace TABMP.NetNext.Simulation
{
    /// <summary>
    /// Reference rule for a deterministic simulation LOD. Every PC derives the same cadence and phase from the
    /// same shared state and entity id, so sleeping an idle entity cannot desync the game. The engine integration
    /// is responsible for only sleeping entities that are provably idle (no path, no target, no nearby enemy).
    /// </summary>
    public static class DeterministicCadence
    {
        /// <summary>Near a colony, or in combat: every tick.</summary>
        public const int Near = 1;

        /// <summary>Mid-range and idle: every second tick.</summary>
        public const int Mid = 2;

        /// <summary>Far and idle: every fourth tick.</summary>
        public const int Far = 4;

        /// <summary>Distance thresholds in cells, measured from the nearest colony command center.</summary>
        public const float NearDistance = 40f;
        public const float MidDistance = 100f;

        public static int CadenceFor(float distanceToColony, bool inCombat, bool hasPath)
        {
            if (inCombat || hasPath || distanceToColony <= NearDistance)
            {
                return Near;
            }
            if (distanceToColony <= MidDistance)
            {
                return Mid;
            }
            return Far;
        }

        /// <summary>The entity's stable phase within its cadence. All PCs compute the same value.</summary>
        public static int Phase(ulong entityId, int cadence)
        {
            if (cadence <= 1)
            {
                return 0;
            }
            ulong h = entityId * 0x9E3779B97F4A7C15UL;
            h ^= h >> 33;
            h *= 0xff51afd7ed558ccdUL;
            h ^= h >> 33;
            return (int)(h % (ulong)cadence);
        }

        /// <summary>True when the entity is due on this tick.</summary>
        public static bool IsDue(long tick, int cadence, ulong entityId)
        {
            if (cadence <= 1)
            {
                return true;
            }
            return (tick % cadence) == Phase(entityId, cadence);
        }

        /// <summary>The next tick the entity is due, at or after <paramref name="tick"/>.</summary>
        public static long NextDue(long tick, int cadence, ulong entityId)
        {
            if (cadence <= 1)
            {
                return tick;
            }
            int phase = Phase(entityId, cadence);
            int current = (int)(tick % cadence);
            int delta = phase - current;
            if (delta < 0)
            {
                delta += cadence;
            }
            return tick + delta;
        }
    }
}
