namespace TABMP.MP;

/// <summary>Where the session is: nothing running, saving the start state, loading it, the lockstep running, or the game over.</summary>
public enum SessionState
{
	Idle,
	Saving,
	Loading,
	Running,
	Finished
}
