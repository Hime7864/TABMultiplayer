using System;

namespace TABMP;

public sealed class SeedEntry
{
	public DateTime When;

	public int Seed;

	public int Theme;

	public string ThemeName = "";

	public float Duration = 1f;

	public float Population = 1f;

	public string GameName = "";

	public string Label = "";

	public bool Favourite;

	public string Title
	{
		get
		{
			if (string.IsNullOrWhiteSpace(Label))
			{
				if (string.IsNullOrWhiteSpace(GameName))
				{
					return "Seed " + Seed;
				}
				return GameName;
			}
			return Label;
		}
	}

	public bool SameMap(SeedEntry o)
	{
		if (o != null && o.Seed == Seed && o.Theme == Theme && Math.Abs(o.Duration - Duration) < 0.01f)
		{
			return Math.Abs(o.Population - Population) < 0.01f;
		}
		return false;
	}
}
