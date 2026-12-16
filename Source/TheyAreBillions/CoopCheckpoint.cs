using System.IO;
using System.Text;

// Wire order. Hash each ordered column independently so one player's report
// can identify differences without transferring units, saves or player data.
internal sealed class CoopCheckpoint
{
	internal enum Part
	{
		Tick, PhysicsStep, SpawnId, WorldRandom, BehaviourRandom, Economy, Actors,
		Roster, InfectedPositions, OtherPositions, Health, Commands, Count
	}

	internal const int Size = (int)Part.Count * sizeof(ulong);
	private readonly ulong[] values = new ulong[(int)Part.Count];

	internal ulong this[Part part]
	{
		get => values[(int)part];
		set => values[(int)part] = value;
	}

	internal void Mix(Part part, ulong value)
	{
		ref ulong hash = ref values[(int)part];
		hash = unchecked((hash ^ value) * 1099511628211UL);
	}

#if COLONY_CHECK
	internal ulong Digest
	{
		get
		{
			ulong hash = 14695981039346656037UL;
			foreach (ulong value in values) hash = unchecked((hash ^ value) * 1099511628211UL);
			return hash;
		}
	}
#endif

	internal void Write(BinaryWriter writer)
	{
		foreach (ulong value in values) writer.Write(value);
	}

	internal static CoopCheckpoint Read(BinaryReader reader)
	{
		var result = new CoopCheckpoint();
		for (int i = 0; i < result.values.Length; i++) result.values[i] = reader.ReadUInt64();
		return result;
	}

	internal bool Matches(CoopCheckpoint other)
	{
		for (int i = 0; i < values.Length; i++)
			if (values[i] != other.values[i]) return false;
		return true;
	}

	internal string Compare(CoopCheckpoint other, int first, int second)
	{
		var report = new StringBuilder($"Field: seat {first} / seat {second} (* = different)\n");
		for (Part part = 0; part < Part.Count; part++)
		{
			string format = part == Part.Tick || part == Part.PhysicsStep || part == Part.Actors ? "D" : "X16";
			report.Append(this[part] == other[part] ? "  " : "* ").Append(part).Append(": ")
				.Append(this[part].ToString(format)).Append(" / ").AppendLine(other[part].ToString(format));
		}
		return report.ToString();
	}
}
