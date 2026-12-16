#if COLONY_CHECK
using System;
using System.IO;
using System.Linq;

internal static partial class ZXParty
{
    // Reuse the pipe when the last player returns. A departed score must not
    // survive as the replacement's score, even for the same account.
    internal static void CheckScoreDeparture()
    {
        byte last = (byte)(PlayerCount - 1);
        var before = Scores.ToArray();
        ReceiveScore(last, 1, 1);
        ReceiveScore(last, 0, int.MaxValue);
        if (!Scores.SequenceEqual(before)) throw new InvalidDataException("Spoofed or invalid CPU score accepted");
        SyncRoster(last, Clock.ElapsedMilliseconds);
        if (Scores[last] != 0 || !Recommendation(out int tested, out _).HasValue || tested != last)
            throw new InvalidDataException("Departed player still limits the party");
        SyncRoster(CheckCount, Clock.ElapsedMilliseconds);
        if (Recommendation(out _, out _).HasValue) throw new InvalidDataException("Replacement inherited a score");
    }
}

internal sealed partial class ZXPartyMenu
{
    private int benchStep;
    private bool checkedDeparture, retested;
    private (int Size, int Population) expected;

    internal bool ExerciseBenchmark(CoopSetup original, Action<string> capture, Action<string> record)
    {
        Update();
        if (CheckMapError != null) throw new InvalidDataException(CheckMapError);
        if (!StagePreviewReady) return false;
        if (shownMap.Revision == 1)
        {
            if (ZXParty.IsHost) ZXParty.Configure(original);
            return false;
        }
        if (shownMap.Revision == 3)
        {
            if (shownMap.Seed != original.Seed || shownMap.Theme != original.Theme || shownMap.Spawn != original.Spawn ||
                shownMap.DaysIndex != original.DaysIndex || shownMap.SizeIndex != expected.Size || shownMap.PopulationIndex != expected.Population)
                throw new InvalidDataException("Preset changed unrelated settings or differs from local recommendation");
            if (page == Page.Benchmark) back.Activate();
            capture("Applied");
            record($"Applied {CoopSetup.Sizes[expected.Size]} / {CoopSetup.Population[expected.Population]}%; seed and rules intact");
            return true;
        }
        switch (benchStep)
        {
            case 0:
                capture("Party");
                break;
            case 1:
                if (ZXParty.IsHost || ZXParty.PlayerCount <= 2)
                {
                    setupTab.Activate();
                    capture("Setup");
                }
                break;
            case 2:
                benchmark.Open.Activate();
                if (page != Page.Benchmark || !primary.Enabled || benchmark.Apply.Enabled)
                    throw new InvalidDataException("Untested party could apply a preset or could not run a test");
                capture("Missing");
                break;
            case 3:
                primary.Activate();
                if (ZXParty.CpuScore(ZXParty.LocalSeat) != CoopPerformance.Testing || primary.Enabled)
                    throw new InvalidDataException("Benchmark did not enter a single running state");
                capture("Running");
                break;
            default:
                if (ZXParty.Recommendation(out int count, out byte lowest) is not { } pick)
                {
                    if (benchmark.Apply.Enabled) throw new InvalidDataException("Applied a partial result");
                    return false;
                }
                if (count != ZXParty.CheckCount || benchmark.Apply.Enabled != (ZXParty.IsHost && !original.IsWorkshop))
                    throw new InvalidDataException("Wrong participants or preset authority");
                expected = pick;
                if (benchStep == 4)
                {
                    var measured = Enumerable.Range(0, count).Select(i => ZXParty.CpuScore((byte)i));
                    record($"Scores: {string.Join(", ", measured)}; host reserve {CoopPerformance.HostReserve(count)}%; limiting seat {lowest}");
                    capture("Scores");
                    break;
                }
                if (original.IsWorkshop) return true;
                if (!ZXParty.IsHost)
                {
                    if (ZXParty.State == ZXParty.Phase.Connected) ZXParty.Ready();
                    return false;
                }
                if (!ZXParty.CanStart) return false;
                if (!retested)
                {
                    primary.Activate();
                    if (benchmark.Apply.Enabled || !ZXParty.CanStart || ZXParty.Recommendation(out _, out _) != null)
                        throw new InvalidDataException("Retest retained a stale preset or cleared readiness");
                    retested = true;
                    return false;
                }
                if (count > 1 && !checkedDeparture)
                {
                    ZXParty.CheckScoreDeparture();
                    checkedDeparture = true;
                    return false;
                }
                record($"Final limiting seat {lowest}; host measured {ZXParty.CpuScore(0)}, usable {CoopPerformance.Usable(ZXParty.CpuScore(0), count, true)}");
                benchmark.Apply.Activate();
                if (ZXParty.Setup.Revision != 3 || count > 1 && ZXParty.CanStart)
                    throw new InvalidDataException("Preset failed to restage the match");
                break;
        }
        benchStep++;
        return false;
    }
}
#endif
