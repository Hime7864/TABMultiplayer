using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// Teams by colour: which colony each player plays. In the lobby every player picks a colour (<see cref="Pings.Colors"/>,
/// or automatic); players with the same colour are a team and share one colony - its command center, entities,
/// resources and colony state. Everything in the simulation that belongs to a colony (Ownership, Colonies, ColonyParams,
/// ColonyPower, Mayors, the wave split, the team panel, supplies) is keyed by the colony; a player's own things (their
/// commands, cursor, ghosts, order markers, pings) stay keyed by the player, shown in the player's colour.
/// <list type="bullet">
/// <item>The host decides at every lockstep start (<see cref="Begin"/>) and sends the result with Roster and Begin, so the
/// map is the same on every PC before the owners and colonies are rebuilt; a replay takes it from the recording's header.</item>
/// <item>Colours: a picked colour is kept; an automatic one becomes the lowest colour nobody picked. Colonies: a player
/// the level already knows (a resync, a loaded save's .tabmp: by player name) keeps their colony and its colour; the
/// others join the colony of their colour, or else take the lowest colony nobody here plays, in the order of their slots
/// (a new game: the colour groups in order of their first slot are colonies 0, 1, ...). On a loaded save a player who
/// isn't in it never gets a colony of their own: they join a team (the exact rule: <see cref="SaveNewcomers"/>).</item>
/// <item>The level's table (each colony's colour, and every player who has played it) lasts until another level, and is
/// kept in a save's .tabmp (<see cref="ColonySaves"/>), so a reload keeps the teams.</item>
/// </list>
/// Until the first decision every player is their own colony in their own colour (player n: colony n, colour n).
/// </summary>
public static class ColonyMap
{
	public const int Max = 8;

	/// <summary>A player taking part in the decision: slot, name and the colour picked in the lobby (-1 = automatic).</summary>
	public struct Seat
	{
		public int Player;

		public string Name;

		public int Want;

		public Seat(int player, string name, int want)
		{
			Player = player;
			Name = name ?? "";
			Want = (want >= 0 && want < Max) ? want : (-1);
		}
	}

	/// <summary>A level's teams: each colony's colour (-1: not known yet) and every player who has played one, by name.</summary>
	public sealed class Table
	{
		public int[] Colors = new int[0];

		public List<(string name, int colony)> Known = new List<(string, int)>();

		/// <summary>The teams came from a loaded save's .tabmp (kept through that level's resyncs; not saved in a file).</summary>
		public bool Saved;
	}

	private const int WireMagic = 0x4D414554;

	/// <summary>By player slot: the colony and the colour.</summary>
	private static readonly int[] _colony = Identity();

	private static readonly int[] _color = Identity();

	/// <summary>By colony: the colour.</summary>
	private static readonly int[] _colonyColor = Identity();

	/// <summary>The players of the current game.</summary>
	private static int[] _players = new int[0];

	private static int _count;

	/// <summary>This level's table (kept over resyncs; a loaded save's from its .tabmp).</summary>
	private static Table _table = new Table();

	/// <summary>Client: the host's decision received with Begin, applied at the lockstep's start.</summary>
	private static Applied _rx;

	private sealed class Applied
	{
		public int Count;

		public int[] Players;

		public int[] Colony;

		public int[] Color;

		public Table Table;
	}

	private static int[] Identity()
	{
		return Enumerable.Range(0, Max).ToArray();
	}

	/// <summary>A player's colony (player n: colony n until decided; out of range: as given).</summary>
	public static int ColonyOf(int player)
	{
		if (player < 0 || player >= Max)
		{
			return player;
		}
		return _colony[player];
	}

	/// <summary>A player's colour (an index into <see cref="Pings.Colors"/>).</summary>
	public static int ColorOf(int player)
	{
		return _color[(player % Max + Max) % Max];
	}

	/// <summary>A colony's colour (its team's).</summary>
	public static int ColonyColor(int colony)
	{
		return _colonyColor[(colony % Max + Max) % Max];
	}

	/// <summary>The colonies in this game (decided at the lockstep's start; 0 before).</summary>
	public static int Count => _count;

	/// <summary>The players of this game, by slot.</summary>
	public static int[] Players => _players;

	/// <summary>The players of this game in a colony, by slot (not decided yet: player n in colony n).</summary>
	public static IEnumerable<int> PlayersOf(int colony)
	{
		if (_count == 0)
		{
			return (colony >= 0 && colony < Max) ? new int[1] { colony } : new int[0];
		}
		return _players.Where((int p) => _colony[p] == colony);
	}

	/// <summary>
	/// The player who acts alone for a colony (its mayor choice): its player with the lowest slot still in the game at the
	/// tick being simulated (LockstepHub.InAt), the same on every PC; -1 when nobody here plays it.
	/// </summary>
	public static int Lead(int colony)
	{
		LockstepHub n = Session.Instance?.Lock as LockstepHub;
		long tick = TABMP.Sim.SimContext.Tick;
		return PlayersOf(colony).Where((int p) => n == null || n.InAt(p, tick)).DefaultIfEmpty(-1).Min();
	}

	/// <summary>Teammates: two players of the same colony.</summary>
	public static bool SameColony(int a, int b)
	{
		return ColonyOf(a) == ColonyOf(b);
	}

	/// <summary>
	/// The names of a colony's team: the players here in it, or else (nobody plays it now) the ones who played it in this
	/// level; null when nobody is known.
	/// </summary>
	public static string NamesOf(int colony)
	{
		Session s = Session.Instance;
		List<string> list = (from p in PlayersOf(colony)
			select s?.PlayerNameOf(p) into n
			where !string.IsNullOrEmpty(n)
			select n).ToList();
		if (list.Count == 0)
		{
			list = (from k in _table.Known
				where k.colony == colony && k.name.Length > 0
				select k.name).Distinct().ToList();
		}
		if (list.Count != 0)
		{
			return string.Join(", ", list);
		}
		return null;
	}

	/// <summary>"Ann, Bob (orange)", or "Colony 3 (orange)".</summary>
	public static string Label(int colony)
	{
		return (NamesOf(colony) ?? ("Colony " + (colony + 1))) + " (" + Pings.ColorNames[ColonyColor(colony)] + ")";
	}

	/// <summary>This level's table, for a save's .tabmp.</summary>
	public static Table Current => _table;

	/// <summary>A new level: nothing known; the identity map until the next decision.</summary>
	public static void Reset()
	{
		_table = new Table();
		_rx = null;
		SetIdentity();
	}

	/// <summary>A loaded save's teams (its .tabmp), for the next decision: its newcomers join teams (<see cref="SaveNewcomers"/>).</summary>
	public static void Load(Table saved)
	{
		_table = saved ?? new Table();
		_table.Saved = saved != null;
	}

	private static void SetIdentity()
	{
		for (int i = 0; i < Max; i++)
		{
			_colony[i] = i;
			_color[i] = i;
			_colonyColor[i] = i;
		}
		_players = new int[0];
		_count = 0;
	}

	/// <summary>
	/// Session.BeginLockstep, before the owners and colonies are rebuilt (every PC, a resync too): the host decides from
	/// the players here and the level's table (<paramref name="seats"/>, <paramref name="colonies"/>: the colonies the level
	/// has) and keeps it in the recording's header (<paramref name="headerDir"/>); a client takes the host's from Begin; a
	/// replay the header's (<paramref name="recorded"/>; none in an older recording: one colony per player).
	/// </summary>
	public static void Begin(bool client, bool replay, string recorded, List<Seat> seats, int colonies, string headerDir)
	{
		Applied a;
		string who;
		if (client)
		{
			a = _rx;
			_rx = null;
			who = "the host's decision";
			if (a == null)
			{
				Log.Warn("Teams: no teams came with the host's Begin - every player is their own colony");
			}
		}
		else if (replay)
		{
			a = Parse(recorded);
			who = "the recording's";
		}
		else
		{
			List<string> notes = new List<string>();
			a = Decide(seats, _table, colonies, out List<string> left, notes);
			who = "decided here";
			foreach (string item in notes)
			{
				Log.Info("Teams: " + item);
			}
			foreach (string item in left)
			{
				Log.Warn($"Teams: no colony left for {item}: this new game has {Math.Max(1, colonies)} colonies, every one played by a team of another colour - they play the first colony");
			}
			if (headerDir != null)
			{
				try
				{
					File.AppendAllText(Path.Combine(headerDir, "header.txt"), "colonymap=" + Format(a) + "\r\n");
				}
				catch (Exception ex)
				{
					Log.Warn("Teams: the teams couldn't go into the recording's header: " + ex.Message);
				}
			}
		}
		if (a == null)
		{
			SetIdentity();
			return;
		}
		Apply(a);
		Log.Info($"Teams ({who}): {_count} colonies; " + string.Join("; ", Enumerable.Range(0, _count).Select((int c) => $"colony {c} {Pings.ColorNames[ColonyColor(c)]}: " + (PlayersOf(c).Any() ? string.Join(", ", PlayersOf(c).Select((int p) => $"player {p} {Session.Instance?.PlayerNameOf(p) ?? "?"}")) : "nobody here"))));
	}

	private static void Apply(Applied a)
	{
		SetIdentity();
		_count = a.Count;
		_players = a.Players;
		for (int i = 0; i < a.Players.Length; i++)
		{
			_colony[a.Players[i]] = a.Colony[i];
			_color[a.Players[i]] = a.Color[i];
		}
		_table = a.Table;
		for (int c = 0; c < Max; c++)
		{
			int known = (c < _table.Colors.Length) ? _table.Colors[c] : (-1);
			_colonyColor[c] = (known >= 0) ? known : c;
		}
	}

	/// <summary>
	/// Host, NoColonyFor: the players who would get no colony if these played the level now (none: everyone fits), from
	/// this level's table (none before a loaded save's start: <paramref name="useTable"/> false). Never anyone on a loaded
	/// save: a newcomer there always joins a team.
	/// </summary>
	public static List<string> WithoutColony(List<Seat> seats, int colonies, bool useTable)
	{
		Decide(seats, useTable ? _table : new Table(), colonies, out List<string> left, null);
		return left;
	}

	/// <summary>The decision (see the class summary). <paramref name="left"/>: the names of players who got no colony
	/// (they are put in colony 0; only in a new game). <paramref name="notes"/>: what newcomers on a save did, for the log.</summary>
	private static Applied Decide(List<Seat> seats, Table prior, int colonies, out List<string> left, List<string> notes)
	{
		left = new List<string>();
		List<Seat> list = seats.OrderBy((Seat q) => q.Player).ToList();
		int k = Math.Max(1, Math.Min(Max, Math.Max(colonies, prior.Colors.Length)));
		int n = list.Count;
		int[] colors = Enumerable.Repeat(-1, k).ToArray();
		for (int i = 0; i < k && i < prior.Colors.Length; i++)
		{
			colors[i] = prior.Colors[i];
		}
		bool[] played = new bool[k];
		int[] colony = Enumerable.Repeat(-1, n).ToArray();
		int[] color = Enumerable.Repeat(-1, n).ToArray();
		if (k == 1)
		{
			// one colony everyone shares (a single-colony map): every player keeps a colour of their own
			HashSet<int> picked = new HashSet<int>(from q in list
				where q.Want >= 0
				select q.Want);
			for (int i = 0; i < n; i++)
			{
				colony[i] = 0;
				color[i] = (list[i].Want >= 0) ? list[i].Want : Enumerable.Range(0, Max).FirstOrDefault((int q) => !picked.Contains(q));
				picked.Add(color[i]);
			}
			if (colors[0] < 0)
			{
				colors[0] = (n > 0) ? color[0] : 0;
			}
		}
		else
		{
			DecideTeams(list, k, colors, played, colony, color, prior, left, notes);
		}
		Table next = new Table
		{
			Colors = colors,
			Known = prior.Known.Where(((string name, int colony) e) => e.colony < k && !list.Any((Seat q) => q.Name.Length > 0 && string.Equals(q.Name, e.name, StringComparison.OrdinalIgnoreCase))).ToList(),
			Saved = prior.Saved
		};
		for (int i = 0; i < n; i++)
		{
			if (list[i].Name.Length > 0)
			{
				next.Known.Add((list[i].Name, colony[i]));
			}
		}
		return new Applied
		{
			Count = k,
			Players = list.Select((Seat q) => q.Player).ToArray(),
			Colony = colony,
			Color = color,
			Table = next
		};
	}

	/// <summary>Decide with two colonies or more: every player's colour is their colony's.</summary>
	private static void DecideTeams(List<Seat> list, int k, int[] colors, bool[] played, int[] colony, int[] color, Table prior, List<string> left, List<string> notes)
	{
		int n = list.Count;
		// 1. players the level knows keep their colony (by name, each entry once)
		List<(string name, int colony)> known = new List<(string, int)>(prior.Known);
		for (int i = 0; i < n; i++)
		{
			if (list[i].Name.Length == 0)
			{
				continue;
			}
			int j = known.FindIndex(((string name, int colony) e) => e.colony < k && string.Equals(e.name, list[i].Name, StringComparison.OrdinalIgnoreCase));
			if (j >= 0)
			{
				colony[i] = known[j].colony;
				played[colony[i]] = true;
				known.RemoveAt(j);
			}
		}
		// a colony of known players whose colour isn't known (none in the table): the colour of its first player's pick, if free
		for (int i = 0; i < n; i++)
		{
			int c = colony[i];
			if (c >= 0 && colors[c] < 0 && list[i].Want >= 0 && Array.IndexOf(colors, list[i].Want) < 0)
			{
				colors[c] = list[i].Want;
			}
		}
		List<(int i, int c)> joined = null;
		if (prior.Saved && colors.Any((int c) => c >= 0))
		{
			joined = SaveNewcomers(list, k, colors, played, colony);
		}
		else
		{
			NewGameSeats(list, k, colors, played, colony, color, left);
		}
		// the colours of known players and newcomers on a save: their colony's; a colony never coloured: the lowest colour
		// nobody has
		for (int c = 0; c < k; c++)
		{
			if (colors[c] < 0 && played[c])
			{
				HashSet<int> used = new HashSet<int>(colors.Concat(color));
				colors[c] = Enumerable.Range(0, Max).FirstOrDefault((int q) => !used.Contains(q));
			}
		}
		for (int i = 0; i < n; i++)
		{
			if (color[i] < 0)
			{
				color[i] = Math.Max(0, colors[colony[i]]);
			}
		}
		if (joined == null || notes == null)
		{
			return;
		}
		foreach (var (i, c) in joined)
		{
			string who = (list[i].Name.Length > 0) ? list[i].Name : $"player {list[i].Player}";
			List<string> mates = (from j in Enumerable.Range(0, n)
				where j != i && colony[j] == c
				select (list[j].Name.Length > 0) ? list[j].Name : $"player {list[j].Player}").ToList();
			string saved = string.Join(", ", (from e in prior.Known
				where e.colony == c && e.name.Length > 0
				select e.name).Distinct());
			notes.Add($"{who} is new on this save - joins colony {c} ({Pings.ColorNames[colors[c]]})" + ((mates.Count > 0) ? (" with " + string.Join(", ", mates)) : (" - takes it over" + ((saved.Length > 0) ? (" from " + saved + ", who isn't here") : ""))));
		}
	}

	/// <summary>
	/// A loaded save (its teams known): a player who isn't in it never gets a colony of their own. The exact rule (the
	/// launcher's lobby forecast mirrors it), after the players the save knows by name kept their colonies:
	/// <list type="number">
	/// <item>Newcomers in slot order whose picked colour is a colony's colour (colors[c]) go to that colony c - also one
	/// nobody here plays (its player is missing: they take it over).</item>
	/// <item>Then the other newcomers (automatic, or a colour no colony has) in slot order: the colony with the fewest
	/// players here at that moment (everyone placed so far counts), ties to the lowest colony, among the colonies with at
	/// least one player here; none: among the colonies with a colour; none: all.</item>
	/// <item>A newcomer's colour is their colony's (a colony without one gets the lowest colour no colony and no player has).</item>
	/// </list>
	/// Nobody is ever refused. Returns (newcomer, colony) in the order placed.
	/// </summary>
	private static List<(int i, int c)> SaveNewcomers(List<Seat> list, int k, int[] colors, bool[] played, int[] colony)
	{
		int n = list.Count;
		int[] here = new int[k];
		for (int i = 0; i < n; i++)
		{
			if (colony[i] >= 0)
			{
				here[colony[i]]++;
			}
		}
		List<(int i, int c)> joined = new List<(int, int)>();
		for (int i = 0; i < n; i++)
		{
			int c = (colony[i] < 0 && list[i].Want >= 0) ? Array.IndexOf(colors, list[i].Want) : (-1);
			if (c >= 0)
			{
				Place(i, c);
			}
		}
		for (int i = 0; i < n; i++)
		{
			if (colony[i] >= 0)
			{
				continue;
			}
			List<int> candidates = Enumerable.Range(0, k).Where((int q) => here[q] > 0).ToList();
			if (candidates.Count == 0)
			{
				candidates = Enumerable.Range(0, k).Where((int q) => colors[q] >= 0).ToList();
			}
			if (candidates.Count == 0)
			{
				candidates = Enumerable.Range(0, k).ToList();
			}
			Place(i, candidates.OrderBy((int q) => here[q]).ThenBy((int q) => q).First());
		}
		return joined;
		void Place(int i, int c)
		{
			colony[i] = c;
			played[c] = true;
			here[c]++;
			joined.Add((i, c));
		}
	}

	/// <summary>A new game (and its resyncs): the colours, then the colonies (see the class summary).</summary>
	private static void NewGameSeats(List<Seat> list, int k, int[] colors, bool[] played, int[] colony, int[] color, List<string> left)
	{
		int n = list.Count;
		// 2. the colours: a pick is kept; automatic: the lowest colour nobody picked and no colony played here has
		HashSet<int> taken = new HashSet<int>(list.Where((Seat q, int i) => colony[i] < 0 && q.Want >= 0).Select((Seat q) => q.Want));
		for (int c = 0; c < k; c++)
		{
			if (played[c] && colors[c] >= 0)
			{
				taken.Add(colors[c]);
			}
		}
		for (int i = 0; i < n; i++)
		{
			if (colony[i] >= 0)
			{
				continue;
			}
			if (list[i].Want >= 0)
			{
				color[i] = list[i].Want;
				continue;
			}
			color[i] = Enumerable.Range(0, Max).FirstOrDefault((int q) => !taken.Contains(q));
			taken.Add(color[i]);
		}
		// 3. the colonies, in slot order: the colony of the colour, else the lowest nobody here plays (one no other player
		// here wants by its colour first)
		for (int i = 0; i < n; i++)
		{
			if (colony[i] >= 0)
			{
				continue;
			}
			int c = Array.IndexOf(colors, color[i]);
			if (c < 0)
			{
				HashSet<int> wanted = new HashSet<int>();
				for (int j = i + 1; j < n; j++)
				{
					if (colony[j] < 0)
					{
						wanted.Add(color[j]);
					}
				}
				c = Enumerable.Range(0, k).Where((int q) => !played[q] && !(colors[q] >= 0 && wanted.Contains(colors[q]))).DefaultIfEmpty(-1).First();
				if (c < 0)
				{
					c = Enumerable.Range(0, k).Where((int q) => !played[q]).DefaultIfEmpty(-1).First();
				}
				if (c < 0)
				{
					if (k >= 2)
					{
						left.Add((list[i].Name.Length > 0) ? list[i].Name : $"player {list[i].Player}");
					}
					c = 0;
					// the player joins colony 0, so they show in its colour (ColonyColor(0): unset is colour 0)
					color[i] = Math.Max(0, colors[0]);
				}
				else
				{
					colors[c] = color[i];
				}
			}
			colony[i] = c;
			played[c] = true;
		}
	}

	/// <summary>The host's Roster: a player's colour and colony (written after the player's name).</summary>
	public static void WriteRosterEntry(BinaryWriter w, int player)
	{
		w.Write((byte)ColorOf(player));
		w.Write((byte)ColonyOf(player));
	}

	/// <summary>A client's Roster: the host's colour and colony of a player (shown at once; Begin's decision follows).</summary>
	public static void ReadRosterEntry(BinaryReader r, int player)
	{
		int color = r.ReadByte();
		int colony = r.ReadByte();
		if (color >= Max || colony >= Max)
		{
			throw new InvalidDataException("bad colour or colony");
		}
		_color[player] = color;
		_colony[player] = colony;
	}

	/// <summary>The host's Begin message, at its end: the decision and the level's table.</summary>
	public static void Write(BinaryWriter w)
	{
		w.Write(WireMagic);
		w.Write((byte)_count);
		w.Write((byte)_players.Length);
		foreach (int p in _players)
		{
			w.Write((byte)p);
			w.Write((byte)_colony[p]);
			w.Write((byte)_color[p]);
		}
		WriteTable(w, _table);
	}

	/// <summary>A client's Begin message: the host's decision, applied at the lockstep's start.</summary>
	public static void Read(BinaryReader r)
	{
		_rx = null;
		if (r.ReadInt32() != WireMagic)
		{
			throw new InvalidDataException("no teams in Begin");
		}
		int count = r.ReadByte();
		int n = r.ReadByte();
		if (count > Max || n > Max)
		{
			throw new InvalidDataException("bad teams");
		}
		Applied a = new Applied
		{
			Count = count,
			Players = new int[n],
			Colony = new int[n],
			Color = new int[n]
		};
		for (int i = 0; i < n; i++)
		{
			a.Players[i] = r.ReadByte();
			a.Colony[i] = r.ReadByte();
			a.Color[i] = r.ReadByte();
			if (a.Players[i] >= Max || a.Colony[i] >= Max || a.Color[i] >= Max)
			{
				throw new InvalidDataException("bad teams");
			}
		}
		a.Table = ReadTable(r) ?? new Table();
		_rx = a;
	}

	/// <summary>A table (in Begin and at the end of a save's .tabmp).</summary>
	public static void WriteTable(BinaryWriter w, Table t)
	{
		w.Write((byte)t.Colors.Length);
		foreach (int c in t.Colors)
		{
			w.Write((sbyte)c);
		}
		w.Write((byte)Math.Min(255, t.Known.Count));
		foreach (var item in t.Known.Take(255))
		{
			w.Write(item.name ?? "");
			w.Write((byte)item.colony);
			w.Write((sbyte)((item.colony < t.Colors.Length) ? t.Colors[item.colony] : (-1)));
		}
	}

	public static Table ReadTable(BinaryReader r)
	{
		int k = r.ReadByte();
		if (k > Max)
		{
			throw new InvalidDataException("bad teams table");
		}
		Table t = new Table
		{
			Colors = new int[k]
		};
		for (int i = 0; i < k; i++)
		{
			t.Colors[i] = r.ReadSByte();
			if (t.Colors[i] >= Max)
			{
				t.Colors[i] = -1;
			}
		}
		int n = r.ReadByte();
		for (int j = 0; j < n; j++)
		{
			string name = r.ReadStringBounded(256);
			int colony = r.ReadByte();
			r.ReadSByte();
			if (colony < k)
			{
				t.Known.Add((Norm(name), colony));
			}
		}
		return t;
	}

	/// <summary>A table from a .tabmp saved before teams: seat n was player n's colony, in colour n.</summary>
	public static Table FromSeats(string[] names)
	{
		Table t = new Table
		{
			Colors = Enumerable.Range(0, Math.Min(Max, names.Length)).ToArray()
		};
		for (int i = 0; i < t.Colors.Length; i++)
		{
			if (!string.IsNullOrEmpty(names[i]))
			{
				t.Known.Add((Norm(names[i]), i));
			}
		}
		return t;
	}

	/// <summary>A player name as every PC has it (the protocol cuts names to 24 characters, without control characters).</summary>
	public static string Norm(string name)
	{
		string text = new string((name ?? "").Where((char ch) => !char.IsControl(ch)).ToArray()).Trim();
		if (text.Length <= 24)
		{
			return text;
		}
		return text.Substring(0, 24);
	}

	/// <summary>The recording header's "colonymap=": count;colony colours;player:colony:colour,...</summary>
	private static string Format(Applied a)
	{
		return a.Count + ";" + string.Join(",", a.Table.Colors) + ";" + string.Join(",", a.Players.Select((int p, int i) => $"{p}:{a.Colony[i]}:{a.Color[i]}"));
	}

	private static Applied Parse(string text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return null;
		}
		try
		{
			string[] parts = text.Split(';');
			Applied a = new Applied
			{
				Count = int.Parse(parts[0], CultureInfo.InvariantCulture),
				Table = new Table
				{
					Colors = ((parts[1].Length == 0) ? new int[0] : parts[1].Split(',').Select((string v) => int.Parse(v, CultureInfo.InvariantCulture)).ToArray())
				}
			};
			int[][] players = ((parts[2].Length == 0) ? new int[0][] : parts[2].Split(',').Select((string v) => v.Split(':').Select((string x) => int.Parse(x, CultureInfo.InvariantCulture)).ToArray()).ToArray());
			a.Players = players.Select((int[] q) => q[0]).ToArray();
			a.Colony = players.Select((int[] q) => q[1]).ToArray();
			a.Color = players.Select((int[] q) => q[2]).ToArray();
			if (a.Count > Max || a.Players.Concat(a.Colony).Concat(a.Color).Any((int q) => q < 0 || q >= Max))
			{
				return null;
			}
			return a;
		}
		catch (Exception ex) when (ex is FormatException || ex is IndexOutOfRangeException)
		{
			Log.Warn("Teams: the recording's colonymap= couldn't be read (" + ex.Message + ") - one colony per player");
			return null;
		}
	}
}
