using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using DXVision;

// Advisory only. Neither the local timer nor a peer's score is simulation input.
internal static class CoopPerformance
{
    internal const int Testing = -1, MaxScore = 100000;
    internal static bool ValidScore(int value) => value >= Testing && value <= MaxScore;

    // Area drives terrain work even on sparse maps. Give it a quarter of the
    // baseline and scale the rest with infected density. 256 × 256 at 100% = 100.
    internal static int Demand(int size, int population, CoopDistribution distribution)
    {
        int side = CoopSetup.Sizes[size], area = side * side;
        int infectedArea = distribution switch
        {
            CoopDistribution.Fixed => 256 * 256,
            CoopDistribution.Balanced => 256 * side,
            _ => area
        };
        const int scale = 4 * 256 * 256;
        return (100 * area + 3 * infectedArea * CoopSetup.Population[population] + scale / 2) / scale;
    }

    internal static string Load(int demand) => demand switch
    {
        <= 85 => "Light",
        <= 110 => "Moderate",
        < 200 => "High",
        < 400 => "Very high",
        _ => "Extreme"
    };

    // Keep late-game headroom. On the reference PC (~2250 routes/s), 512 at
    // 150% already missed the 30 Hz budget. Do not recommend a 512 map based
    // on a CPU sample alone: this test measures neither graphics nor memory.
    // In increasing demand order. Once 100% fits, buy more space with a
    // fixed count, then restore density near colonies before filling the map.
    private static readonly (int Size, int Population, CoopDistribution Distribution)[] Presets = {
        (0, 0, CoopDistribution.Normal), (0, 1, CoopDistribution.Normal),
        (0, 2, CoopDistribution.Normal), (0, 3, CoopDistribution.Normal),
        (1, 3, CoopDistribution.Fixed), (1, 3, CoopDistribution.Balanced), (1, 3, CoopDistribution.Normal),
        (2, 3, CoopDistribution.Balanced), (2, 3, CoopDistribution.Normal)
    };

    // Policy margin, not a measurement of Steam. Only the host services every
    // guest link. Everyone still simulates the additional colonies locally.
    internal const int ReservePerGuest = 8;
    internal static int HostReserve(int players) => ReservePerGuest * (players - 1);
    internal static int Usable(int score, int players, bool host) =>
        !host || score <= 0 ? score : Math.Max(1, score * (100 - HostReserve(players)) / 100);

    internal static (int Size, int Population, CoopDistribution Distribution)? Recommend(int[] scores, int players, out int tested, out byte limitingLink)
    {
        tested = 0;
        limitingLink = 0;
        int slowest = int.MaxValue;
        for (byte link = 0; link < players; ++link)
        {
            int usable = Usable(scores[link], players, link == 0);
            if (usable <= 0) continue;
            ++tested;
            if (usable < slowest) { slowest = usable; limitingLink = link; }
        }
        if (tested != players) return null;
        int budget = slowest / (8 + players);
        for (int i = Presets.Length - 1; i > 0; --i)
        {
            var preset = Presets[i];
            if (Demand(preset.Size, preset.Population, preset.Distribution) <= budget) return preset;
        }
        return Presets[0];
    }

    internal static int Measure(CancellationToken token)
    {
        // Use the gameplay pathfinder, but never the live world's grid, workers,
        // route cache or RNG. Four walls with alternating gaps force detours.
        var cells = new uint[64, 64];
        for (int x = 12; x < 60; x += 12)
        for (int y = 0; y < 64; ++y)
            if (Math.Abs(y - (x % 24 == 0 ? 44 : 19)) > 3) cells[x, y] = 1;
        var finder = DXWorldGrid.CreatePathFinder(cells);
        const int routes = 8;
        void Batch()
        {
            for (int i = 0; i < routes; ++i)
            {
                token.ThrowIfCancellationRequested();
                if (finder.FindPath(new Point(4, 4 + i * 8), new Point(59, 59 - i * 8), 1u) == null)
                    throw new InvalidOperationException("Benchmark route is blocked.");
            }
        }
        Batch(); // Exclude JIT, heap growth and first use of the grid.
        var samples = new int[5];
        var timer = new Stopwatch();
        for (int i = 0; i < samples.Length; ++i)
        {
            int completed = 0;
            timer.Restart();
            do { Batch(); completed += routes; } while (timer.ElapsedMilliseconds < 200);
            samples[i] = Math.Max(1, Math.Min(MaxScore, (int)Math.Round(completed / timer.Elapsed.TotalSeconds)));
        }
        Array.Sort(samples);
        return samples[samples.Length / 2];
    }
}
