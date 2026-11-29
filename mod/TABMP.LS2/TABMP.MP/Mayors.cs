using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

public static class Mayors
{
	private static Type _closure;

	private static MethodInfo _apply;

	private static FieldInfo _male;

	private static FieldInfo _female;

	private static object _latest;

	private static int _round;

	private static bool _roundOpen;

	private static long _suppressPauseUntil = -1L;

	private static int _myVoteRound;

	private static readonly Dictionary<int, Dictionary<int, string>> _votes = new Dictionary<int, Dictionary<int, string>>();

	private static readonly Dictionary<string, string> _names = new Dictionary<string, string>();

	private static readonly HashSet<int> _decided = new HashSet<int>();

	private static byte[] _pendingResult;

	public static int Players => Session.Instance?.PlayerCount ?? 2;

	public static bool SuppressPauseBroadcast
	{
		get
		{
			Session instance = Session.Instance;
			if (instance == null || !instance.Coop)
			{
				return false;
			}
			if (_roundOpen)
			{
				return true;
			}
			long num = instance.Lock?.NextTick ?? (-1);
			if (num >= 0)
			{
				return num <= _suppressPauseUntil;
			}
			return false;
		}
	}

	public static string Status
	{
		get
		{
			Session s = Session.Instance;
			if (s == null || !s.Coop || !_roundOpen)
			{
				return null;
			}
			_votes.TryGetValue(_round, out var value);
			string value2;
			string text = ((value != null && value.TryGetValue(s.Me, out value2)) ? NameOf(value2) : "not yet");
			int num = value?.Keys.Count((int k) => k != s.Me) ?? 0;
			return "MAYOR VOTE: you " + text + ", other player " + ((num > 0) ? "voted" : "choosing");
		}
	}

	private static string NameOf(string id)
	{
		if (!_names.TryGetValue(id, out var value) || string.IsNullOrEmpty(value))
		{
			return id;
		}
		return value;
	}

	private static string MayorName(object mayor)
	{
		try
		{
			return (mayor?.GetType().GetProperty("Name")?.GetValue(mayor) as string) ?? "";
		}
		catch
		{
			return "";
		}
	}

	public static void Patch(Harmony h)
	{
		_closure = G.T("Class39+<>c__DisplayClass208_0");
		_apply = G.M("Class39+<>c__DisplayClass208_0::method_2");
		_male = G.F("Class39+<>c__DisplayClass208_0::zxmayor_0");
		_female = G.F("Class39+<>c__DisplayClass208_0::zxmayor_1");
		h.Patch(AccessTools.Constructor(_closure), null, new HarmonyMethod(typeof(Mayors), "CtorPostfix"));
		h.Patch(_apply, new HarmonyMethod(typeof(Mayors), "ApplyPrefix"));
		try
		{
			MethodInfo original = G.M("Class39::method_31");
			h.Patch(original, new HarmonyMethod(typeof(Mayors), "ShowPrefix"), new HarmonyMethod(typeof(Mayors), "ShowPostfix"), new HarmonyMethod(typeof(Mayors), "ShowTranspiler"));
		}
		catch (Exception e)
		{
			Log.Error("Mayor window patch (co-op vote rounds) failed", e);
		}
	}

	private static IEnumerable<CodeInstruction> ShowTranspiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo getter = AccessTools.PropertyGetter(typeof(DXModalScreen), "IsInModal");
		MethodInfo mine = AccessTools.Method(typeof(Mayors), "IsInModalForMayor");
		int i = 0;
		foreach (CodeInstruction item in code)
		{
			if (item.Calls(getter))
			{
				item.opcode = OpCodes.Call;
				item.operand = mine;
				i++;
			}
			yield return item;
		}
		Log.Info($"Mayor window: {i} modal check(s) replaced");
	}

	public static bool IsInModalForMayor()
	{
		if (!Session.LockstepRunning)
		{
			return DXModalScreen.IsInModal;
		}
		return false;
	}

	private static void ShowPrefix()
	{
		if (Session.LockstepRunning)
		{
			_round++;
			_roundOpen = true;
			Session instance = Session.Instance;
			Log.Info($"Mayor window {_round} opening before tick {instance?.Lock?.NextTick}" + ((instance != null && instance.Coop) ? " (co-op vote)" : ""));
		}
	}

	private static void ShowPostfix()
	{
		if (!Session.LockstepRunning)
		{
			return;
		}
		Session instance = Session.Instance;
		if (instance == null || !instance.Coop)
		{
			return;
		}
		try
		{
			_names[Id(_male.GetValue(_latest))] = MayorName(_male.GetValue(_latest));
			_names[Id(_female.GetValue(_latest))] = MayorName(_female.GetValue(_latest));
		}
		catch
		{
		}
		instance.ShowNotice("Choose your mayor: both players vote. Most votes wins; a tie is decided by a coin flip.", 8000);
		if (!_votes.TryGetValue(_round, out var value))
		{
			return;
		}
		foreach (KeyValuePair<int, string> item in value)
		{
			if (item.Key != instance.Me)
			{
				instance.ShowNotice("The other player voted for " + NameOf(item.Value));
			}
		}
	}

	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null || !instance.Coop || !Session.LockstepRunning)
		{
			return;
		}
		if (_pendingResult != null && _latest != null)
		{
			byte[] pendingResult = _pendingResult;
			_pendingResult = null;
			Log.Warn("Mayor: applying the host's result that arrived before this window opened");
			using (SimContext.Enter())
			{
				Apply(pendingResult, own: false);
				return;
			}
		}
		if (instance.HostMode)
		{
			TryDecide();
		}
	}

	private static void LocalVote(object inst, object mayor)
	{
		Session instance = Session.Instance;
		if (!_roundOpen || inst != _latest)
		{
			Log.Warn("Mayor vote click on a window that isn't the open round");
			return;
		}
		if (_myVoteRound == _round)
		{
			instance.ShowNotice("You voted for " + NameOf(_votes[_round][instance.Me]) + " - waiting for the other player", 4000);
			return;
		}
		string text = Id(mayor);
		_names[text] = MayorName(mayor);
		_myVoteRound = _round;
		AddVote(_round, instance.Me, text);
		Log.Info($"Mayor vote round {_round}: this player ({instance.Me}) votes {text}");
		instance.CoopSendMayorVote(_round, instance.Me, text, _names[text]);
		bool flag = _votes[_round].Count >= Players;
		instance.ShowNotice("You voted for " + NameOf(text) + (flag ? "" : " - waiting for the other player's vote"));
		if (instance.HostMode)
		{
			TryDecide();
		}
	}

	public static void OnRemoteVote(int round, int player, string id, string name)
	{
		Session instance = Session.Instance;
		if (!string.IsNullOrEmpty(name))
		{
			_names[id] = name;
		}
		AddVote(round, player, id);
		Log.Info(string.Format("Mayor vote round {0}: player {1} votes {2} (this machine is at round {3}, window {4})", round, player, id, _round, _roundOpen ? "open" : "closed"));
		if (instance != null)
		{
			instance.ShowNotice("The other player voted for " + NameOf(id));
			if (instance.HostMode)
			{
				TryDecide();
			}
		}
	}

	private static void AddVote(int round, int player, string id)
	{
		if (!_votes.TryGetValue(round, out var value))
		{
			value = (_votes[round] = new Dictionary<int, string>());
		}
		if (!value.ContainsKey(player))
		{
			value[player] = id;
		}
	}

	private static void TryDecide()
	{
		Session instance = Session.Instance;
		if (instance != null && instance.HostMode && _roundOpen && _latest != null && !_decided.Contains(_round) && _votes.TryGetValue(_round, out var value) && value.Count >= Players)
		{
			var tally = (from x in value.Values
				group x by x into g
				select new
				{
					Id = g.Key,
					N = g.Count()
				} into x
				orderby x.N descending
				select x).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
			List<string> list = (from x in tally
				where x.N == tally[0].N
				select x.Id).ToList();
			string text = ((list.Count == 1) ? list[0] : list[new Random().Next(list.Count)]);
			Log.Info($"Mayor vote round {_round}: " + string.Join(", ", tally.Select(x => $"{x.Id} x{x.N}")) + ((list.Count > 1) ? (" - tie, coin flip: " + text) : (" - " + text + " wins")));
			_decided.Add(_round);
			object latest = _latest;
			object value2 = _male.GetValue(latest);
			object value3 = _female.GetValue(latest);
			int idx = ((!(Id(value2) == text)) ? 1 : 0);
			instance.RecordBetweenTicks(CmdKind.ChooseMayor, Encode(idx, Id(value2), Id(value3), text));
		}
	}

	private static void AnnounceResult(string chosen)
	{
		Session instance = Session.Instance;
		if (instance != null && instance.Coop)
		{
			Dictionary<int, string> value;
			string text = ((!_votes.TryGetValue(_round, out value) || value.Count <= 0) ? (NameOf(chosen) + " was chosen") : ((value.Values.Distinct().ToList().Count == 1) ? ("both players voted for " + NameOf(chosen)) : ((value.Values.Count((string x) => x == chosen) * 2 > value.Count) ? (NameOf(chosen) + " won the vote") : ("the vote was tied - the coin flip chose " + NameOf(chosen)))));
			instance.ShowNotice("New mayor: " + text, 8000);
			instance.CoopNote($"Mayor round {_round}: {text}");
		}
	}

	private static void CtorPostfix(object __instance)
	{
		_latest = __instance;
	}

	private static bool ApplyPrefix(object __instance, object __0)
	{
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		if (Session.Instance.Coop)
		{
			LocalVote(__instance, __0);
			return false;
		}
		if (Session.Instance.Recording || Session.Instance.Replaying)
		{
			int idx = ((__0 != _male.GetValue(__instance)) ? 1 : 0);
			if (Session.Instance.Recording)
			{
				Session.Instance.RecordBetweenTicks(CmdKind.ChooseMayor, Encode(idx, Id(_male.GetValue(__instance)), Id(_female.GetValue(__instance)), Id(__0)));
			}
			return false;
		}
		return false;
	}

	private static string Id(object mayor)
	{
		try
		{
			return (mayor?.GetType().GetProperty("ID")?.GetValue(mayor) as string) ?? "";
		}
		catch
		{
			return "";
		}
	}

	private static byte[] Encode(int idx, string male, string female, string chosen)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write((byte)idx);
		binaryWriter.Write(male);
		binaryWriter.Write(female);
		binaryWriter.Write(chosen);
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	private static object ById(string id)
	{
		Type type = G.T("ZX.ZXMayor");
		FieldInfo[] fields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		for (int i = 0; i < fields.Length; i++)
		{
			if (!(fields[i].GetValue(null) is IDictionary dictionary))
			{
				continue;
			}
			foreach (DictionaryEntry item in dictionary)
			{
				if (item.Value != null && type.IsInstanceOfType(item.Value) && Id(item.Value) == id)
				{
					return item.Value;
				}
			}
		}
		return null;
	}

	public static void Apply(byte[] data, bool own)
	{
		object latest = _latest;
		if (latest == null)
		{
			Session instance = Session.Instance;
			if (instance != null && instance.Coop && instance.IsClient)
			{
				_pendingResult = data;
				Log.Warn("ChooseMayor: the host's result arrived before this machine's mayor window opened - kept until it opens");
			}
			else
			{
				Log.Warn("ChooseMayor: no mayor window open (already chosen?)");
			}
			return;
		}
		_latest = null;
		_roundOpen = false;
		_suppressPauseUntil = Session.Instance?.Lock?.NextTick ?? (-1);
		object obj = ((data[0] == 0) ? _male.GetValue(latest) : _female.GetValue(latest));
		if (data.Length > 1)
		{
			BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
			binaryReader.ReadByte();
			string text = binaryReader.ReadString();
			string text2 = binaryReader.ReadString();
			string text3 = binaryReader.ReadString();
			string text4 = Id(_male.GetValue(latest));
			string text5 = Id(_female.GetValue(latest));
			if (text4 == text && text5 == text2)
			{
				Log.Info("ChooseMayor: " + text3 + " (same candidates as recorded: " + text4 + " / " + text5 + ")");
			}
			else
			{
				Log.Warn("ChooseMayor: CANDIDATES DIFFER - recorded " + text + " / " + text2 + ", offered here " + text4 + " / " + text5 + "; applying the recorded choice " + text3);
			}
			if (text3 == text4)
			{
				obj = _male.GetValue(latest);
			}
			else if (text3 == text5)
			{
				obj = _female.GetValue(latest);
			}
			else
			{
				object obj2 = ById(text3);
				if (obj2 != null)
				{
					obj = obj2;
				}
				else
				{
					Log.Error("ChooseMayor: recorded mayor " + text3 + " not found in the mayor table");
				}
			}
		}
		bool active = Replay.Active;
		Replay.Active = true;
		try
		{
			AnnounceResult(Id(obj));
		}
		catch (Exception ex)
		{
			Log.Warn("Mayor result notice: " + ex.Message);
		}
		try
		{
			_apply.Invoke(latest, new object[1] { obj });
		}
		catch (Exception ex2)
		{
			Log.Error("ChooseMayor apply failed", ex2.InnerException ?? ex2);
		}
		try
		{
			object obj3 = Hud.LevelState();
			if (!(obj3?.GetType().GetProperty("BonusEntityTemplates")?.GetValue(obj3) is IDictionary dictionary))
			{
				return;
			}
			List<string> list = new List<string>();
			foreach (DictionaryEntry item in dictionary)
			{
				object obj4 = null;
				try
				{
					obj4 = typeof(DXProject).GetMethod("EntityTemplateFromID")?.Invoke(DXProject.Current, new object[1] { item.Key });
				}
				catch
				{
				}
				list.Add(string.Format("{0} x{1}", (obj4 == null) ? ("template " + item.Key?.ToString() + " NOT FOUND") : obj4.GetType().GetProperty("Name")?.GetValue(obj4), item.Value));
			}
			Log.Info("Mayor bonus entities: " + ((list.Count == 0) ? "none" : string.Join(", ", list)));
		}
		catch (Exception ex3)
		{
			Log.Warn("Mayor bonus log: " + ex3.Message);
		}
		finally
		{
			Replay.Active = active;
		}
	}

	public static void Reset()
	{
		_latest = null;
		_round = 0;
		_roundOpen = false;
		_suppressPauseUntil = -1L;
		_myVoteRound = 0;
		_votes.Clear();
		_decided.Clear();
		_pendingResult = null;
	}
}
