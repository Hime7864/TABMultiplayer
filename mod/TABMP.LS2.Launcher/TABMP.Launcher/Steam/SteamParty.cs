using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Steamworks;

namespace TABMP.Launcher.Steam;

public enum PartyPhase
{
	None,
	Creating,
	Joining,
	Lobby
}

public sealed class PartyMember
{
	public ulong Id;

	public string Name;

	public bool Ready;

	public bool IsHost;

	public string ModVersion;

	/// <summary>Runs the same TABMP version as the host (required to play together).</summary>
	public bool VersionOk;

	public bool IsMe;
}

/// <summary>What a party's game starts with: whose game, its password, how many players, and which start it is.</summary>
public sealed class PartyLaunch
{
	public ulong HostId;

	public string Password;

	public int Players;

	public string Session;
}

/// <summary>
/// The Steam party: a friends-only Steam lobby of They Are Billions players running TABMP. The lobby owner hosts.
/// <para>Lobby data (host): "tabmp" = 1, "ver" (TABMP version), "info" (the host's game, for the members), "state"
/// ("lobby" or "started"), and once started "pw" (the game password), "session" (a new id per start) and "players".
/// Member data: "ready" (1/0) and "ver".</para>
/// <para>When the host starts, the members' launchers see a new "session" and raise <see cref="LaunchRequested"/>;
/// a player who joins after the start doesn't launch by itself (<see cref="HostStarted"/> lets the window offer it).</para>
/// </summary>
public static class SteamParty
{
	public static PartyPhase Phase { get; internal set; }

	public static bool InParty => Phase == PartyPhase.Lobby && LobbyId != 0;

	public static ulong LobbyId { get; internal set; }

	public static ulong HostId { get; internal set; }

	public static bool IsHost => InParty && HostId == SteamService.MyId;

	public static int MaxMembers { get; internal set; } = 2;

	public static IReadOnlyList<PartyMember> Members { get; internal set; } = new List<PartyMember>();

	public static bool MyReady { get; internal set; }

	public static string HostInfo { get; internal set; } = "";

	public static bool HostStarted => CurrentLaunch != null;

	public static PartyLaunch CurrentLaunch { get; internal set; }

	public static event Action Changed;

	public static event Action<string> Error;

	public static event Action<PartyLaunch> LaunchRequested;

	internal static void RaiseChanged()
	{
		Changed?.Invoke();
	}

	internal static void RaiseError(string why)
	{
		LauncherLog.Warn("Steam party: " + why);
		Error?.Invoke(why);
	}

	internal static void RaiseLaunch(PartyLaunch l)
	{
		LauncherLog.Info($"Steam party: the host started the game (session {l.Session}, {l.Players} players)");
		LaunchRequested?.Invoke(l);
	}

	public static void Create(int maxMembers)
	{
		if (!SteamService.Available || Phase == PartyPhase.Creating || Phase == PartyPhase.Joining)
		{
			return;
		}
		SteamPartyNative.Create(Math.Max(2, Math.Min(Config.MaxPlayers, maxMembers)));
	}

	public static void Join(ulong lobbyId)
	{
		if (!SteamService.Available || lobbyId == 0 || lobbyId == LobbyId || Phase == PartyPhase.Creating || Phase == PartyPhase.Joining)
		{
			return;
		}
		SteamPartyNative.Join(lobbyId);
	}

	public static void Leave()
	{
		if (!SteamService.Available)
		{
			return;
		}
		SteamPartyNative.Leave();
	}

	public static void SetReady(bool ready)
	{
		if (InParty)
		{
			MyReady = ready;
			SteamPartyNative.SetMemberData("ready", ready ? "1" : "0");
			SteamPartyNative.Refresh();
		}
	}

	public static bool Invite(ulong friendId)
	{
		return InParty && SteamPartyNative.Invite(friendId);
	}

	public static void SetMaxMembers(int n)
	{
		if (IsHost)
		{
			SteamPartyNative.SetMaxMembers(Math.Max(2, Math.Min(Config.MaxPlayers, n)));
		}
	}

	public static void SetHostInfo(string summary)
	{
		if (IsHost && summary != HostInfo)
		{
			HostInfo = summary ?? "";
			SteamPartyNative.SetLobbyData("info", HostInfo);
		}
	}

	/// <summary>Host: marks the party's game as started (a new password and session) and returns what to start with.</summary>
	public static PartyLaunch Start(int players)
	{
		if (!IsHost)
		{
			return null;
		}
		PartyLaunch l = new PartyLaunch
		{
			HostId = SteamService.MyId,
			Password = Random(12),
			Players = Math.Max(2, Math.Min(Config.MaxPlayers, players)),
			Session = Random(8)
		};
		SteamPartyNative.SetLobbyData("pw", l.Password);
		SteamPartyNative.SetLobbyData("players", l.Players.ToString());
		SteamPartyNative.SetLobbyData("session", l.Session);
		SteamPartyNative.SetLobbyData("state", "started");
		SteamPartyNative.SeenSession = l.Session;
		CurrentLaunch = l;
		LauncherLog.Info($"Steam party: starting the game for {l.Players} players (session {l.Session})");
		return l;
	}

	/// <summary>Every <see cref="SteamService.Pump"/>: a periodic refresh (lobby callbacks can be missed while busy).</summary>
	internal static void Tick()
	{
		if (InParty && Environment.TickCount - SteamPartyNative.LastRefresh > 1000)
		{
			SteamPartyNative.Refresh();
		}
	}

	private static string Random(int bytes)
	{
		byte[] b = new byte[bytes];
		using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
		{
			rng.GetBytes(b);
		}
		return string.Concat(b.Select((byte x) => x.ToString("x2")));
	}
}

/// <summary>The Steamworks side of <see cref="SteamParty"/> (only called once Steam is available).</summary>
internal static class SteamPartyNative
{
	private static CallResult<LobbyCreated_t> _created;

	private static CallResult<LobbyEnter_t> _entered;

	private static int _wantMax = 2;

	internal static int LastRefresh;

	/// <summary>The "session" seen last: a different one means the host started (again).</summary>
	internal static string SeenSession;

	private static string _lastSignature = "";

	public static void Install(List<IDisposable> keep)
	{
		_created = CallResult<LobbyCreated_t>.Create(OnCreated);
		_entered = CallResult<LobbyEnter_t>.Create(OnEntered);
		keep.Add(_created);
		keep.Add(_entered);
		keep.Add(Callback<LobbyChatUpdate_t>.Create(delegate(LobbyChatUpdate_t p)
		{
			ulong lobby = p.m_ulSteamIDLobby;
			SteamService.Post(delegate
			{
				if (lobby == SteamParty.LobbyId)
				{
					Refresh();
				}
			});
		}));
		keep.Add(Callback<LobbyDataUpdate_t>.Create(delegate(LobbyDataUpdate_t p)
		{
			ulong lobby = p.m_ulSteamIDLobby;
			SteamService.Post(delegate
			{
				if (lobby == SteamParty.LobbyId)
				{
					Refresh();
				}
			});
		}));
	}

	public static void Create(int max)
	{
		LeaveQuiet();
		_wantMax = max;
		SteamParty.Phase = PartyPhase.Creating;
		SteamParty.RaiseChanged();
		_created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, max));
		LauncherLog.Info($"Steam party: creating a lobby for {max}");
	}

	private static void OnCreated(LobbyCreated_t r, bool ioFailure)
	{
		if (ioFailure || r.m_eResult != EResult.k_EResultOK || r.m_ulSteamIDLobby == 0)
		{
			SteamParty.Phase = PartyPhase.None;
			SteamParty.RaiseChanged();
			SteamParty.RaiseError(ioFailure ? "Steam didn't answer while creating the party." : ("Steam couldn't create the party (" + r.m_eResult + ")."));
			return;
		}
		CSteamID lobby = new CSteamID(r.m_ulSteamIDLobby);
		SteamMatchmaking.SetLobbyData(lobby, "tabmp", "1");
		SteamMatchmaking.SetLobbyData(lobby, "ver", ModInfo.Version);
		SteamMatchmaking.SetLobbyData(lobby, "state", "lobby");
		SteamMatchmaking.SetLobbyData(lobby, "info", SteamParty.HostInfo ?? "");
		SteamMatchmaking.SetLobbyData(lobby, "max", _wantMax.ToString());
		SteamMatchmaking.SetLobbyJoinable(lobby, true);
		LauncherLog.Info($"Steam party: lobby {r.m_ulSteamIDLobby} created");
		Entered(r.m_ulSteamIDLobby);
	}

	public static void Join(ulong lobbyId)
	{
		LeaveQuiet();
		SteamParty.Phase = PartyPhase.Joining;
		SteamParty.RaiseChanged();
		_entered.Set(SteamMatchmaking.JoinLobby(new CSteamID(lobbyId)));
		LauncherLog.Info($"Steam party: joining lobby {lobbyId}");
	}

	private static void OnEntered(LobbyEnter_t r, bool ioFailure)
	{
		if (ioFailure || r.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
		{
			SteamParty.Phase = PartyPhase.None;
			SteamParty.RaiseChanged();
			string why = ioFailure ? "Steam didn't answer." : ((EChatRoomEnterResponse)r.m_EChatRoomEnterResponse) switch
			{
				EChatRoomEnterResponse.k_EChatRoomEnterResponseDoesntExist => "the party doesn't exist any more.",
				EChatRoomEnterResponse.k_EChatRoomEnterResponseNotAllowed => "you aren't allowed in.",
				EChatRoomEnterResponse.k_EChatRoomEnterResponseFull => "the party is full.",
				_ => "Steam said " + (EChatRoomEnterResponse)r.m_EChatRoomEnterResponse + ".",
			};
			SteamParty.RaiseError("Couldn't join the party: " + why);
			return;
		}
		CSteamID lobby = new CSteamID(r.m_ulSteamIDLobby);
		if (SteamMatchmaking.GetLobbyData(lobby, "tabmp") != "1")
		{
			SteamMatchmaking.LeaveLobby(lobby);
			SteamParty.Phase = PartyPhase.None;
			SteamParty.RaiseChanged();
			SteamParty.RaiseError("That Steam lobby isn't a TABMP party.");
			return;
		}
		// a game already running when we come in isn't launched by itself (the window offers to join it)
		SeenSession = SteamMatchmaking.GetLobbyData(lobby, "session");
		Entered(r.m_ulSteamIDLobby);
		string hostVer = SteamMatchmaking.GetLobbyData(lobby, "ver");
		if (hostVer != ModInfo.Version)
		{
			SteamParty.RaiseError("The host runs TABMP " + hostVer + ", you run " + ModInfo.Version + ": you both need the same version to play.");
		}
	}

	private static void Entered(ulong lobbyId)
	{
		SteamParty.LobbyId = lobbyId;
		SteamParty.Phase = PartyPhase.Lobby;
		SteamParty.MyReady = false;
		SteamParty.CurrentLaunch = null;
		_lastSignature = "";
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "ver", ModInfo.Version);
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "ready", "0");
		SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobbyId);
		Refresh();
	}

	public static void Leave()
	{
		LeaveQuiet();
		SteamParty.RaiseChanged();
	}

	private static void LeaveQuiet()
	{
		if (SteamParty.LobbyId != 0)
		{
			SteamMatchmaking.LeaveLobby(new CSteamID(SteamParty.LobbyId));
			LauncherLog.Info($"Steam party: left lobby {SteamParty.LobbyId}");
		}
		SteamFriends.ClearRichPresence();
		SteamParty.LobbyId = 0;
		SteamParty.HostId = 0;
		SteamParty.Phase = PartyPhase.None;
		SteamParty.Members = new List<PartyMember>();
		SteamParty.MyReady = false;
		SteamParty.CurrentLaunch = null;
		SteamParty.HostInfo = "";
		SeenSession = null;
	}

	public static void SetMemberData(string key, string value)
	{
		if (SteamParty.LobbyId != 0)
		{
			SteamMatchmaking.SetLobbyMemberData(new CSteamID(SteamParty.LobbyId), key, value);
		}
	}

	public static void SetLobbyData(string key, string value)
	{
		if (SteamParty.LobbyId != 0)
		{
			SteamMatchmaking.SetLobbyData(new CSteamID(SteamParty.LobbyId), key, value ?? "");
		}
	}

	public static void SetMaxMembers(int n)
	{
		SteamParty.MaxMembers = n;
		if (SteamParty.LobbyId != 0)
		{
			SteamMatchmaking.SetLobbyData(new CSteamID(SteamParty.LobbyId), "max", n.ToString());
			SteamMatchmaking.SetLobbyMemberLimit(new CSteamID(SteamParty.LobbyId), n);
		}
		SteamParty.RaiseChanged();
	}

	public static bool Invite(ulong friend)
	{
		bool ok = SteamMatchmaking.InviteUserToLobby(new CSteamID(SteamParty.LobbyId), new CSteamID(friend));
		LauncherLog.Info($"Steam party: invited {friend} ({(ok ? "sent" : "failed")})");
		return ok;
	}

	/// <summary>Reads the lobby (members, ready flags, versions, host data); raises Changed and LaunchRequested as needed.</summary>
	public static void Refresh()
	{
		LastRefresh = Environment.TickCount;
		ulong lobbyId = SteamParty.LobbyId;
		if (lobbyId == 0)
		{
			return;
		}
		CSteamID lobby = new CSteamID(lobbyId);
		ulong owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
		int n = SteamMatchmaking.GetNumLobbyMembers(lobby);
		if (n <= 0)
		{
			// we were dropped from the lobby (Steam disconnect)
			LeaveQuiet();
			SteamParty.RaiseChanged();
			SteamParty.RaiseError("The party was closed.");
			return;
		}
		string hostVer = SteamMatchmaking.GetLobbyData(lobby, "ver");
		List<PartyMember> members = new List<PartyMember>();
		for (int i = 0; i < n; i++)
		{
			CSteamID m = SteamMatchmaking.GetLobbyMemberByIndex(lobby, i);
			string ver = SteamMatchmaking.GetLobbyMemberData(lobby, m, "ver") ?? "";
			members.Add(new PartyMember
			{
				Id = m.m_SteamID,
				Name = SteamService.NameOf(m.m_SteamID),
				Ready = SteamMatchmaking.GetLobbyMemberData(lobby, m, "ready") == "1",
				IsHost = m.m_SteamID == owner,
				ModVersion = ver,
				VersionOk = ver == "" || ver == hostVer,
				IsMe = m.m_SteamID == SteamService.MyId
			});
		}
		members = members.OrderByDescending((PartyMember m) => m.IsHost).ThenBy((PartyMember m) => m.Id).ToList();
		bool hostChanged = owner != SteamParty.HostId;
		SteamParty.HostId = owner;
		SteamParty.Members = members;
		SteamParty.HostInfo = SteamMatchmaking.GetLobbyData(lobby, "info") ?? "";
		if (int.TryParse(SteamMatchmaking.GetLobbyData(lobby, "max"), out var max) && max >= 2)
		{
			SteamParty.MaxMembers = Math.Min(Config.MaxPlayers, max);
		}
		if (hostChanged && owner == SteamService.MyId)
		{
			// the host left and Steam made us the owner: our lobby data now counts
			SteamMatchmaking.SetLobbyData(lobby, "ver", ModInfo.Version);
			SteamMatchmaking.SetLobbyData(lobby, "state", "lobby");
			SteamMatchmaking.SetLobbyData(lobby, "session", "");
			SteamParty.CurrentLaunch = null;
		}
		string state = SteamMatchmaking.GetLobbyData(lobby, "state");
		string session = SteamMatchmaking.GetLobbyData(lobby, "session") ?? "";
		if (state == "started" && session != "")
		{
			if (SteamParty.CurrentLaunch == null || SteamParty.CurrentLaunch.Session != session)
			{
				int.TryParse(SteamMatchmaking.GetLobbyData(lobby, "players"), out var players);
				SteamParty.CurrentLaunch = new PartyLaunch
				{
					HostId = owner,
					Password = SteamMatchmaking.GetLobbyData(lobby, "pw") ?? "",
					Players = Math.Max(2, Math.Min(Config.MaxPlayers, players)),
					Session = session
				};
			}
		}
		else
		{
			SteamParty.CurrentLaunch = null;
		}
		string signature = string.Join("|", members.Select((PartyMember m) => $"{m.Id}:{m.Ready}:{m.Name}:{m.ModVersion}")) + "|" + owner + "|" + SteamParty.HostInfo + "|" + state + "|" + session + "|" + SteamParty.MaxMembers;
		if (signature != _lastSignature)
		{
			_lastSignature = signature;
			SteamFriends.SetRichPresence("status", $"TABMP party ({members.Count}/{SteamParty.MaxMembers})");
			SteamParty.RaiseChanged();
		}
		if (SteamParty.CurrentLaunch != null && owner != SteamService.MyId && session != SeenSession)
		{
			SeenSession = session;
			SteamParty.RaiseLaunch(SteamParty.CurrentLaunch);
		}
	}
}
