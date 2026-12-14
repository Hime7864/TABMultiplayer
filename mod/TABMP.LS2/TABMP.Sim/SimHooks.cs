using System;
using System.Threading;
using DXVision;

namespace TABMP.Sim;

/// <summary>
/// The mod's implementation of the engine hooks (woven or rebuilt DXVision): each hook forwards to the same logic as
/// the matching Harmony patch in <see cref="Patches"/> / <see cref="SimContext"/>, so both engine kinds behave alike.
/// A hook returning true (or a value) means "handled - the engine skips its own code".
/// </summary>
internal sealed class SimHooks : DXSimHooks
{
	public override DXRandom HelperRandom
	{
		get
		{
			if (!Patches.MP)
			{
				return null;
			}
			return Patches.HelperRandom;
		}
	}

	public override DXRandom BehaviourRandom
	{
		get
		{
			if (!Patches.MP)
			{
				return null;
			}
			return Patches.BehaviourRandom;
		}
	}

	public override bool OutsideSimulation => OutsideTouch.Outside;

	public override bool UpdateGameLogic(DXGame game)
	{
		return !Patches.UpdateGameLogic_Prefix(game);
	}

	public override bool LoadPhysics(DXGame game)
	{
		return !Patches.LoadPhysics_Prefix(game);
	}

	public override void PausedChanged(DXGame game, bool paused)
	{
		Patches.Paused_Postfix(paused);
	}

	public override bool NextRandom(DXRandom random, out uint value)
	{
		return SimContext.TryNext(random, out value);
	}

	public override void RandomCreated(DXRandom random)
	{
		Patches.RandomCtor_Postfix(random);
	}

	public override void RandomSeeded(DXRandom random, int seed)
	{
		if (SimContext.InSim && SimContext.Active)
		{
			SimContext.MarkNative(random, seed);
		}
	}

	public override bool KeyPressed(DXKeys key, out bool pressed)
	{
		pressed = false;
		return !Patches.KeyPressed_Prefix(key, ref pressed);
	}

	public override void BeginVisual()
	{
		SimContext.EnterVisual();
	}

	public override void EndVisual()
	{
		SimContext.ExitVisual();
	}

	public override void EntityIdAssigned(DXEntity entity, ulong id)
	{
		Patches.EntityId_Postfix(entity, id);
	}

	public override bool NextGuidPart(out int value)
	{
		if (!Patches.MP)
		{
			value = 0;
			return false;
		}
		value = SimContext.NextGuidPart();
		return true;
	}

	public override bool ForSequential()
	{
		return SimContext.InSim;
	}

	public override bool Defer(Action action)
	{
		return !Patches.Defer_Prefix(action);
	}

	public override bool DeferDelayed(int delayMs, Action action)
	{
		return !Patches.Delay_Prefix(delayMs, action);
	}

	public override bool FindPath(DXWorldGrid.PathFindingRequest request, bool highPriority)
	{
		// the free simulation solves its paths in the tick too (Paths.FreeInTick), or leaves them to the engine's own threads
		if (!SimContext.InSim || !SimContext.Active || (SimContext.Free && !Paths.FreeInTick))
		{
			Interlocked.Increment(ref Paths.OutsideRequests);
			return false;
		}
		Paths.Enqueue(request, highPriority);
		return true;
	}

	public override void PathFindingCancelled(object userData)
	{
		Paths.Cancel(userData);
	}

	public override void PathCacheReset(uint mask, bool all)
	{
		Paths.OnCacheReset(mask, all);
	}

	public override void Touched(int kind, object subject, Delegate action)
	{
		OutsideTouch.Note(kind, subject, action);
	}

	public override void BeginDeserialize()
	{
		SimContext.BeginDeserialize();
	}

	public override void EndDeserialize()
	{
		SimContext.EndDeserialize();
	}
}
