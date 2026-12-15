using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Steamworks;
using TABMP.Launcher.Ui;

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

	/// <summary>Teams by colour: the member's chosen colour (0..7), or -1 = automatic (also a launcher that doesn't publish one).</summary>
	public int Color = -1;
}

/// <summary>What a party's game starts with: whose game, its password, how many players, and which start it is.</summary>
public sealed class PartyLaunch
{
	public ulong HostId;

	public string Password;

	public int Players;

	public string Session;
}

/// <summary>A friend's TABMP party, seen from outside (its lobby data): <see cref="SteamParty.FriendParties"/>.</summary>
public sealed class FriendParty
{
	public ulong FriendId;

	public ulong LobbyId;

	/// <summary>The host's TABMP version.</summary>
	public string Version;

	/// <summary>How many are in the party (0: the host doesn't publish it), and its room.</summary>
	public int Members;

	public int Max;

	/// <summary>The host started the party's game.</summary>
	public bool Started;

	/// <summary>The host removed this player (lobby data "kick").</summary>
	public bool Removed;
}

/// <summary>
/// The Steam party: a friends-only Steam lobby of They Are Billions players running TABMP. The lobby owner hosts.
/// <para>Lobby data (host): "tabmp" = 1, "ver" (TABMP version), "members" (how many are in it, for friends looking from
/// outside), "info" (the host's game, for the members), "state"
/// ("lobby" or "started"), once started "pw" (the game password), "session" (a new id per start) and "players", and
/// "kick" (the Steam ids the host removed, ';' separated: their launchers leave, and refuse to join again while listed),
/// and "saveteams" (resuming a save: its teams, <see cref="SaveTeams.Format"/>; "" for a new game or a save without them).
/// Member data: "ready" (1/0), "ver" and "color" (teams by colour: 0..7, -1 or missing = automatic).</para>
/// <para>Save pictures (host, while it has a save with pictures picked): "shots" = "1;&lt;id&gt;;&lt;seat&gt;,&lt;escaped
/// name&gt;;..." and per picture "shot&lt;i&gt;" = "&lt;id&gt;:&lt;JPEG in base64&gt;" (at most 8, each under Steam's 8 KB
/// per value). A picture's id prefix tells a member that it belongs to the "shots" it read (the keys aren't updated
/// together). Launchers that don't know the keys ignore them.</para>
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

	public static IReadOnlyList<PartyMember> Members { get; internal set; } = new List<PartyMember>();

	public static bool MyReady { get; internal set; }

	/// <summary>Teams by colour: this player's chosen colour (-1 = automatic), published as member data "color".</summary>
	public static int MyColor { get; internal set; } = -1;

	public static string HostInfo { get; internal set; } = "";

	/// <summary>The pictures of the bases in the host's picked save (a member: as received, null until complete or without any).</summary>
	internal static List<SaveShot> HostShots { get; set; }

	/// <summary>A member: the teams of the save the host resumes (lobby data "saveteams"), or null.</summary>
	internal static SaveTeams SaveTeams { get; set; }

	/// <summary>The most pictures the host publishes, and the largest JPEG (its base64 and id fit in one lobby value).</summary>
	internal const int MaxShots = 8;

	internal const int MaxShotBytes = 5800;

	public static bool HostStarted => CurrentLaunch != null;

	public static PartyLaunch CurrentLaunch { get; internal set; }

	public static event Action Changed;

	public static event Action<string> Error;

	public static event Action<PartyLaunch> LaunchRequested;

	/// <summary>The friends in a TABMP party other than this player's (by name), as read at the last <see cref="ScanFriendParties"/>.</summary>
	public static IReadOnlyList<FriendParty> FriendParties { get; internal set; } = new List<FriendParty>();

	public static event Action FriendPartiesChanged;

	internal static void RaiseFriendPartiesChanged()
	{
		FriendPartiesChanged?.Invoke();
	}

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

	/// <summary>
	/// Back from a finished co-op game ("--party-return &lt;lobby&gt; &lt;host&gt;", the game's Continue at its end): the
	/// party it was played in and its host (0: none). <see cref="BeginReturn"/> joins it again.
	/// </summary>
	public static ulong ReturnLobby { get; private set; }

	public static ulong ReturnHost { get; private set; }

	public static bool Returning => ReturnLobby != 0 && ReturnHost != 0;

	/// <summary>While looking for the host's new party (the old one was gone): until when, and the next friends scan.</summary>
	private static bool _lookingForHost;

	private static int _lookUntil;

	private static int _nextLook;

	/// <summary>How long a member looks for the host's new party when the old one is gone (ms).</summary>
	private const int LookForHostMs = 120000;

	public static void SetReturn(ulong lobby, ulong host)
	{
		ReturnLobby = lobby;
		ReturnHost = host;
	}

	internal static void EndReturn()
	{
		ReturnLobby = 0;
		ReturnHost = 0;
		_lookingForHost = false;
	}

	/// <summary>
	/// Back into the party of the game that just ended: joins it again (members come back ready; its host asks for the
	/// party back for a few minutes, see "reclaim" in <see cref="SteamPartyNative.Refresh"/>). If Steam has closed it
	/// (everyone left at once), its host makes a new party and the others join that one as soon as their friends list
	/// shows it.
	/// </summary>
	public static void BeginReturn()
	{
		if (!Returning || !SteamService.Available)
		{
			EndReturn();
			return;
		}
		LauncherLog.Info($"Steam party: back from the game - joining party {ReturnLobby} again (host {ReturnHost}, {SteamService.NameOf(ReturnHost)})");
		_lookUntil = Environment.TickCount + LookForHostMs;
		SteamPartyNative.Join(ReturnLobby);
	}

	/// <summary>Joining the returned-to party failed: the host makes a new one, the others look for it. True when handled.</summary>
	internal static bool ReturnJoinFailed(ulong lobby)
	{
		if (!Returning || lobby != ReturnLobby)
		{
			return false;
		}
		if (ReturnHost == SteamService.MyId)
		{
			LauncherLog.Info($"Steam party: party {lobby} is gone - making a new one for the same players");
			EndReturn();
			Create();
		}
		else
		{
			LauncherLog.Info($"Steam party: party {lobby} is gone - looking for {SteamService.NameOf(ReturnHost)}'s new party");
			_lookingForHost = true;
			_nextLook = Environment.TickCount;
		}
		return true;
	}

	/// <summary>A member looking for the host's new party: a friends scan every 2 s until it shows up, then joins it.</summary>
	private static void LookForHost()
	{
		if (!_lookingForHost || Phase != PartyPhase.None)
		{
			return;
		}
		FriendParty p = FriendParties.FirstOrDefault((FriendParty f) => f.FriendId == ReturnHost && f.LobbyId != ReturnLobby && WhyNotJoin(f) == null);
		if (p != null)
		{
			LauncherLog.Info($"Steam party: {SteamService.NameOf(ReturnHost)}'s new party {p.LobbyId} found - joining it");
			_lookingForHost = false;
			ReturnLobby = p.LobbyId;
			SteamPartyNative.Join(p.LobbyId);
			return;
		}
		if (Environment.TickCount - _lookUntil > 0)
		{
			string host = SteamService.NameOf(ReturnHost);
			EndReturn();
			RaiseError("Couldn't find " + host + "'s party again - join it from Friends playing when it shows up.");
			return;
		}
		if (Environment.TickCount - _nextLook >= 0)
		{
			_nextLook = Environment.TickCount + 2000;
			ScanFriendParties();
		}
	}

	/// <summary>Creates the party: room for <see cref="Config.MaxPlayers"/> (you included).</summary>
	public static void Create()
	{
		if (!SteamService.Available || Phase == PartyPhase.Creating || Phase == PartyPhase.Joining)
		{
			return;
		}
		SteamPartyNative.Create();
	}

	public static void Join(ulong lobbyId)
	{
		if (!SteamService.Available || lobbyId == 0 || lobbyId == LobbyId || Phase == PartyPhase.Creating || Phase == PartyPhase.Joining)
		{
			return;
		}
		SteamPartyNative.Join(lobbyId);
	}

	/// <summary>
	/// Looks for friends in a TABMP party (the lobby Steam reports for their game, else their rich presence "connect")
	/// and asks Steam for those lobbies' data; <see cref="FriendPartiesChanged"/> follows when what's known changes.
	/// </summary>
	public static void ScanFriendParties()
	{
		if (SteamService.Available && SteamService.Pumping)
		{
			SteamPartyNative.ScanFriends();
		}
	}

	/// <summary>Why this player can't join a friend's party right now (null: they can).</summary>
	public static string WhyNotJoin(FriendParty p)
	{
		if (Phase != PartyPhase.None)
		{
			return "Leave your party to join";
		}
		if (p.Version != ModInfo.Version)
		{
			return string.IsNullOrEmpty(p.Version) ? "Another TABMP version" : "Runs TABMP " + p.Version + " (you: " + ModInfo.Version + ")";
		}
		if (p.Removed)
		{
			return "The host removed you";
		}
		if (p.Started)
		{
			return "Game in progress";
		}
		if (p.Members >= p.Max)
		{
			return "Full";
		}
		return null;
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

	/// <summary>Teams by colour: this player's colour (-1 = automatic), into the party's member data while in one.</summary>
	public static void SetColor(int color)
	{
		MyColor = color >= 0 && color < 8 ? color : -1;
		if (InParty)
		{
			SteamPartyNative.SetMemberData("color", MyColor.ToString());
			SteamPartyNative.Refresh();
		}
	}

	/// <summary>Invites a friend; the host takes them off the removed list first (an invite is a welcome back).</summary>
	public static bool Invite(ulong friendId)
	{
		if (!InParty)
		{
			return false;
		}
		if (IsHost && SteamPartyNative.Kicked.Remove(friendId))
		{
			SteamPartyNative.PublishKicked();
		}
		return SteamPartyNative.Invite(friendId);
	}

	/// <summary>Host: hands the party to another member (Steam makes them the lobby owner: they choose and start the game).</summary>
	public static bool MakeHost(ulong memberId)
	{
		return IsHost && memberId != SteamService.MyId && SteamPartyNative.MakeHost(memberId);
	}

	/// <summary>
	/// Host: removes a member. Steam can't kick, so the id goes into the lobby data "kick": that member's launcher leaves
	/// and won't join again while it's listed (until the host invites them again).
	/// </summary>
	public static void Kick(ulong memberId)
	{
		if (IsHost && memberId != SteamService.MyId && SteamPartyNative.Kicked.Add(memberId))
		{
			SteamPartyNative.PublishKicked();
			LauncherLog.Info($"Steam party: removed {memberId} ({SteamService.NameOf(memberId)})");
		}
	}

	/// <summary>Opens a Steam user's profile: in the Steam overlay when this process has one, else in the Steam client.</summary>
	public static void OpenProfile(ulong id)
	{
		if (id == 0 || (SteamService.Available && SteamPartyNative.OverlayToUser(id)))
		{
			return;
		}
		try
		{
			System.Diagnostics.Process.Start("steam://url/SteamIDPage/" + id);
		}
		catch (Exception ex)
		{
			RaiseError("Couldn't open the Steam profile: " + ex.Message);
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

	/// <summary>
	/// Host: publishes the pictures of the picked save's bases; <paramref name="id"/> names that set ("": none) and
	/// <paramref name="make"/> makes them (only when the set changed).
	/// </summary>
	internal static void SetHostShots(string id, Func<List<SaveShot>> make)
	{
		if (!IsHost || (id ?? "") == SteamPartyNative.PublishedShotsId)
		{
			return;
		}
		List<SaveShot> shots = id == "" ? null : make();
		HostShots = shots;
		SteamPartyNative.PublishShots(id ?? "", shots);
	}

	/// <summary>Host: publishes the teams of the save it resumes ("": none, <see cref="SaveTeams.Format"/>).</summary>
	internal static void SetSaveTeams(string teams)
	{
		if (IsHost && (teams ?? "") != SteamPartyNative.PublishedSaveTeams)
		{
			SteamPartyNative.PublishedSaveTeams = teams ?? "";
			SteamPartyNative.SetLobbyData("saveteams", teams ?? "");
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
		LookForHost();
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
	/// <summary>
	/// The Steamworks-typed fields, apart: Mono (Wine Mono under Proton) lays out a class's fields when it compiles a
	/// method calling into it, so <see cref="SteamParty"/>'s methods could not be compiled before Steamworks.NET resolves.
	/// </summary>
	private static class Calls
	{
		internal static CallResult<LobbyCreated_t> Created;

		internal static CallResult<LobbyEnter_t> Entered;
	}

	internal static int LastRefresh;

	/// <summary>The "session" seen last: a different one means the host started (again).</summary>
	internal static string SeenSession;

	private static string _lastSignature = "";

	/// <summary>When this owner last handed the party back to a returning host (TickCount).</summary>
	private static int _handBackAt = Environment.TickCount - 10000;

	/// <summary>
	/// This player hosted the party's last game and is back in it (member data "reclaim" = 1) until it owns the party
	/// again or <see cref="ReclaimMs"/> pass: the owner Steam picked meanwhile hands it back. Only then - a host that
	/// hands the party to someone else later keeps it handed over.
	/// </summary>
	private static bool _reclaiming;

	private static int _reclaimUntil;

	private const int ReclaimMs = 180000;

	public static void Install(List<IDisposable> keep)
	{
		Calls.Created = CallResult<LobbyCreated_t>.Create(OnCreated);
		Calls.Entered = CallResult<LobbyEnter_t>.Create(OnEntered);
		keep.Add(Calls.Created);
		keep.Add(Calls.Entered);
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
				else if (_friendLobbies.Any(f => f.lobby == lobby))
				{
					BuildFriendParties();
				}
			});
		}));
	}

	public static void Create()
	{
		LeaveQuiet();
		SteamParty.Phase = PartyPhase.Creating;
		SteamParty.RaiseChanged();
		Calls.Created.Set(SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypeFriendsOnly, Config.MaxPlayers));
		LauncherLog.Info($"Steam party: creating a lobby for {Config.MaxPlayers}");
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
		SteamMatchmaking.SetLobbyJoinable(lobby, true);
		LauncherLog.Info($"Steam party: lobby {r.m_ulSteamIDLobby} created");
		Entered(r.m_ulSteamIDLobby);
	}

	public static void Join(ulong lobbyId)
	{
		LeaveQuiet();
		SteamParty.Phase = PartyPhase.Joining;
		SteamParty.RaiseChanged();
		Calls.Entered.Set(SteamMatchmaking.JoinLobby(new CSteamID(lobbyId)));
		LauncherLog.Info($"Steam party: joining lobby {lobbyId}");
	}

	private static void OnEntered(LobbyEnter_t r, bool ioFailure)
	{
		if (ioFailure || r.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
		{
			SteamParty.Phase = PartyPhase.None;
			SteamParty.RaiseChanged();
			if (SteamParty.ReturnJoinFailed(r.m_ulSteamIDLobby))
			{
				return;
			}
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
		if (ReadKicked(lobby).Contains(SteamService.MyId))
		{
			SteamMatchmaking.LeaveLobby(lobby);
			SteamParty.Phase = PartyPhase.None;
			SteamParty.RaiseChanged();
			SteamParty.RaiseError("The host removed you from this party: you can join it again once they invite you.");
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
		PublishedShotsId = null;
		PublishedSaveTeams = null;
		_saveTeams = null;
		_shotsHeader = null;
		SteamParty.HostShots = null;
		SteamParty.SaveTeams = null;
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "ver", ModInfo.Version);
		// back from a game: a member is ready for the next run at once (the host starts it)
		bool ready = SteamParty.Returning && SteamParty.ReturnHost != SteamService.MyId;
		SteamParty.MyReady = ready;
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "ready", ready ? "1" : "0");
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "color", SteamParty.MyColor.ToString());
		// back from hosting the game: the party is asked back (it may have gone to another member meanwhile)
		_reclaiming = SteamParty.Returning && SteamParty.ReturnHost == SteamService.MyId;
		_reclaimUntil = Environment.TickCount + ReclaimMs;
		SteamMatchmaking.SetLobbyMemberData(new CSteamID(lobbyId), "reclaim", _reclaiming ? "1" : "0");
		SteamFriends.SetRichPresence("connect", "+connect_lobby " + lobbyId);
		if (SteamParty.Returning)
		{
			LauncherLog.Info($"Steam party: back in party {lobbyId}" + (ready ? " (ready)" : ""));
			SteamParty.EndReturn();
		}
		Refresh();
	}

	public static void Leave()
	{
		LeaveQuiet();
		SteamParty.RaiseChanged();
	}

	/// <summary>The members the host removed (lobby data "kick"), as read last (the host: as it publishes them).</summary>
	internal static readonly HashSet<ulong> Kicked = new HashSet<ulong>();

	private static HashSet<ulong> ReadKicked(CSteamID lobby)
	{
		HashSet<ulong> ids = new HashSet<ulong>();
		foreach (string s in (SteamMatchmaking.GetLobbyData(lobby, "kick") ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
		{
			if (ulong.TryParse(s, out ulong id))
			{
				ids.Add(id);
			}
		}
		return ids;
	}

	/// <summary>Host: <see cref="Kicked"/> into the lobby data "kick".</summary>
	public static void PublishKicked()
	{
		SetLobbyData("kick", string.Join(";", Kicked));
		Refresh();
	}

	public static bool MakeHost(ulong member)
	{
		bool ok = SteamMatchmaking.SetLobbyOwner(new CSteamID(SteamParty.LobbyId), new CSteamID(member));
		LauncherLog.Info($"Steam party: making {member} ({SteamService.NameOf(member)}) the host ({(ok ? "done" : "Steam refused")})");
		return ok;
	}

	/// <summary>Opens the user's profile in the Steam overlay; false if this process has no overlay.</summary>
	public static bool OverlayToUser(ulong id)
	{
		if (!SteamUtils.IsOverlayEnabled())
		{
			return false;
		}
		SteamFriends.ActivateGameOverlayToUser("steamid", new CSteamID(id));
		return true;
	}

	private static void LeaveQuiet()
	{
		if (SteamParty.LobbyId != 0)
		{
			SteamMatchmaking.LeaveLobby(new CSteamID(SteamParty.LobbyId));
			LauncherLog.Info($"Steam party: left lobby {SteamParty.LobbyId}");
		}
		SteamFriends.ClearRichPresence();
		Forget();
	}

	/// <summary>The party's state back to none, without asking Steam (it may be gone: <see cref="SteamService.Lost"/>).</summary>
	internal static void Forget()
	{
		SteamParty.LobbyId = 0;
		SteamParty.HostId = 0;
		SteamParty.Phase = PartyPhase.None;
		SteamParty.Members = new List<PartyMember>();
		SteamParty.MyReady = false;
		SteamParty.CurrentLaunch = null;
		SteamParty.HostInfo = "";
		Kicked.Clear();
		SeenSession = null;
		PublishedShotsId = null;
		PublishedSaveTeams = null;
		_saveTeams = null;
		_shotsHeader = null;
		SteamParty.HostShots = null;
		SteamParty.SaveTeams = null;
	}

	/// <summary>The "saveteams" this host published last (null: none yet), and (a member) the one read last.</summary>
	internal static string PublishedSaveTeams;

	private static string _saveTeams;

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

	/// <summary>The id of the pictures this host published last (null: none yet), how many keys, and (a member) the "shots" read last.</summary>
	internal static string PublishedShotsId;

	private static int _publishedShots;

	private static string _shotsHeader;

	/// <summary>Host: the pictures into the lobby data (see <see cref="SteamParty"/>), the header last.</summary>
	public static void PublishShots(string id, List<SaveShot> shots)
	{
		if (SteamParty.LobbyId == 0)
		{
			return;
		}
		CSteamID lobby = new CSteamID(SteamParty.LobbyId);
		int n = shots?.Count ?? 0;
		int bytes = 0;
		for (int i = 0; i < n; i++)
		{
			bytes += shots[i].Jpeg.Length;
			if (!SteamMatchmaking.SetLobbyData(lobby, "shot" + i, id + ":" + Convert.ToBase64String(shots[i].Jpeg)))
			{
				LauncherLog.Warn($"Steam party: Steam refused the save picture {i} ({shots[i].Jpeg.Length} bytes)");
			}
		}
		for (int i = n; i < _publishedShots; i++)
		{
			SteamMatchmaking.DeleteLobbyData(lobby, "shot" + i);
		}
		SteamMatchmaking.SetLobbyData(lobby, "shots", n == 0 ? "" : "1;" + id + ";" + string.Join(";", shots.Select((SaveShot s) => s.Seat + "," + Uri.EscapeDataString(s.Name ?? ""))));
		_publishedShots = n;
		PublishedShotsId = id;
		LauncherLog.Info(n == 0 ? "Steam party: no save pictures for the members" : $"Steam party: {n} save pictures published for the members ({bytes / 1024} KB, set {id})");
	}

	/// <summary>A member: the host's pictures from the lobby data, once every one of the set named in "shots" is there.</summary>
	private static void ReadShots(CSteamID lobby)
	{
		string header = SteamMatchmaking.GetLobbyData(lobby, "shots") ?? "";
		if (header == _shotsHeader && (SteamParty.HostShots != null || header == ""))
		{
			return;
		}
		_shotsHeader = header;
		SteamParty.HostShots = null;
		string[] parts = header.Split(';');
		if (parts.Length < 3 || parts[0] != "1" || parts[1] == "")
		{
			return;
		}
		string prefix = parts[1] + ":";
		List<SaveShot> shots = new List<SaveShot>();
		try
		{
			for (int i = 2; i < parts.Length && shots.Count < SteamParty.MaxShots; i++)
			{
				string[] e = parts[i].Split(',');
				string v = SteamMatchmaking.GetLobbyData(lobby, "shot" + (i - 2)) ?? "";
				if (e.Length != 2 || !v.StartsWith(prefix, StringComparison.Ordinal))
				{
					// not all there yet (the next refresh tries again)
					return;
				}
				if (!int.TryParse(e[0], out int seat) || !SaveFiles.SeatOk(seat))
				{
					LauncherLog.Warn("Steam party: the host's save pictures have a bad seat: " + e[0]);
					return;
				}
				shots.Add(new SaveShot { Seat = seat, Name = Uri.UnescapeDataString(e[1]), Jpeg = Convert.FromBase64String(v.Substring(prefix.Length)) });
			}
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Steam party: the host's save pictures couldn't be read: " + ex.Message);
			return;
		}
		SteamParty.HostShots = shots;
		LauncherLog.Info($"Steam party: the host's save pictures received ({shots.Count}, {shots.Sum((SaveShot s) => s.Jpeg.Length) / 1024} KB, set {parts[1]}): " + string.Join(", ", shots.Select((SaveShot s) => s.Seat + " " + s.Name)));
	}

	public static bool Invite(ulong friend)
	{
		bool ok = SteamMatchmaking.InviteUserToLobby(new CSteamID(SteamParty.LobbyId), new CSteamID(friend));
		LauncherLog.Info($"Steam party: invited {friend} ({(ok ? "sent" : "failed")})");
		return ok;
	}

	/// <summary>The friends in a lobby of this game, as found by the last <see cref="ScanFriends"/>.</summary>
	private static List<(ulong friend, ulong lobby)> _friendLobbies = new List<(ulong friend, ulong lobby)>();

	private static string _friendPartiesSignature = "";

	public static void ScanFriends()
	{
		List<(ulong friend, ulong lobby)> found = new List<(ulong friend, ulong lobby)>();
		int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
		for (int i = 0; i < n; i++)
		{
			CSteamID id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
			if (!SteamFriends.GetFriendGamePlayed(id, out FriendGameInfo_t game) || game.m_gameID.AppID().m_AppId != SteamService.AppId)
			{
				continue;
			}
			// Steam shows a friend's joinable lobby with their game; the rich presence every party member sets says it too
			ulong lobby = game.m_steamIDLobby.IsValid() && game.m_steamIDLobby.IsLobby() ? game.m_steamIDLobby.m_SteamID : SteamLaunch.LobbyFromConnect(SteamFriends.GetFriendRichPresence(id, "connect"));
			if (lobby != 0)
			{
				found.Add((id.m_SteamID, lobby));
			}
		}
		_friendLobbies = found;
		foreach (ulong lobby in found.Select(f => f.lobby).Distinct())
		{
			SteamMatchmaking.RequestLobbyData(new CSteamID(lobby));
		}
		BuildFriendParties();
	}

	/// <summary>
	/// The friends' parties from the lobby data Steam has, without this player's own (a lobby whose data hasn't come yet,
	/// or no TABMP party, is left out). Also after joining or leaving a party (<see cref="SteamParty.ScanFriendParties"/>).
	/// </summary>
	private static void BuildFriendParties()
	{
		List<FriendParty> list = new List<FriendParty>();
		foreach ((ulong friend, ulong lobbyId) in _friendLobbies)
		{
			CSteamID lobby = new CSteamID(lobbyId);
			if (lobbyId == SteamParty.LobbyId || SteamMatchmaking.GetLobbyData(lobby, "tabmp") != "1")
			{
				continue;
			}
			int.TryParse(SteamMatchmaking.GetLobbyData(lobby, "members"), out int members);
			int max = SteamMatchmaking.GetLobbyMemberLimit(lobby);
			list.Add(new FriendParty
			{
				FriendId = friend,
				LobbyId = lobbyId,
				Version = SteamMatchmaking.GetLobbyData(lobby, "ver") ?? "",
				Members = members,
				Max = max > 0 ? max : Config.MaxPlayers,
				Started = SteamMatchmaking.GetLobbyData(lobby, "state") == "started",
				Removed = ReadKicked(lobby).Contains(SteamService.MyId)
			});
		}
		list = list.OrderBy(p => SteamService.NameOf(p.FriendId), StringComparer.CurrentCultureIgnoreCase).ToList();
		string signature = string.Join("|", list.Select(p => $"{p.FriendId}:{p.LobbyId}:{p.Version}:{p.Members}/{p.Max}:{p.Started}:{p.Removed}"));
		if (signature != _friendPartiesSignature)
		{
			_friendPartiesSignature = signature;
			SteamParty.FriendParties = list;
			SteamParty.RaiseFriendPartiesChanged();
		}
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
		if (owner != SteamService.MyId || owner != SteamParty.HostId)
		{
			// the host's list is its own (a new host takes the list over)
			Kicked.Clear();
			Kicked.UnionWith(ReadKicked(lobby));
		}
		if (owner != SteamService.MyId && Kicked.Contains(SteamService.MyId))
		{
			LeaveQuiet();
			SteamParty.RaiseChanged();
			SteamParty.RaiseError("The host removed you from the party.");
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
				IsMe = m.m_SteamID == SteamService.MyId,
				Color = int.TryParse(SteamMatchmaking.GetLobbyMemberData(lobby, m, "color"), out int color) && color >= 0 && color < 8 ? color : -1
			});
		}
		members = members.OrderByDescending((PartyMember m) => m.IsHost).ThenBy((PartyMember m) => m.Id).ToList();
		if (owner == SteamService.MyId && SteamMatchmaking.GetLobbyData(lobby, "members") != n.ToString())
		{
			// friends looking at the party from outside can't count its members
			SteamMatchmaking.SetLobbyData(lobby, "members", n.ToString());
		}
		bool hostChanged = owner != SteamParty.HostId;
		SteamParty.HostId = owner;
		SteamParty.Members = members;
		SteamParty.HostInfo = SteamMatchmaking.GetLobbyData(lobby, "info") ?? "";
		if (_reclaiming && (owner == SteamService.MyId || Environment.TickCount - _reclaimUntil > 0))
		{
			// the party is ours again (or nobody gave it back in time): stop asking
			_reclaiming = false;
			SteamMatchmaking.SetLobbyMemberData(lobby, "reclaim", "0");
		}
		if (owner == SteamService.MyId && Environment.TickCount - _handBackAt > 3000)
		{
			// the host of the last game is back (its game closed after the game's end): it hosts again
			foreach (PartyMember m in members)
			{
				if (!m.IsMe && SteamMatchmaking.GetLobbyMemberData(lobby, new CSteamID(m.Id), "reclaim") == "1")
				{
					_handBackAt = Environment.TickCount;
					bool ok = SteamMatchmaking.SetLobbyOwner(lobby, new CSteamID(m.Id));
					LauncherLog.Info($"Steam party: {m.Name} hosted the last game and is back - handing the party back ({(ok ? "done" : "Steam refused")})");
					break;
				}
			}
		}
		if (hostChanged && owner == SteamService.MyId)
		{
			// the host left (or handed the party over) and Steam made us the owner: our lobby data now counts
			SteamMatchmaking.SetLobbyData(lobby, "ver", ModInfo.Version);
			SteamMatchmaking.SetLobbyData(lobby, "state", "lobby");
			SteamMatchmaking.SetLobbyData(lobby, "session", "");
			SteamParty.CurrentLaunch = null;
			PublishedShotsId = null;
			PublishedSaveTeams = null;
		}
		if (owner != SteamService.MyId)
		{
			ReadShots(lobby);
			string teams = SteamMatchmaking.GetLobbyData(lobby, "saveteams") ?? "";
			if (teams != _saveTeams)
			{
				_saveTeams = teams;
				SteamParty.SaveTeams = SaveTeams.Parse(teams);
			}
		}
		else
		{
			SteamParty.SaveTeams = null;
			_saveTeams = null;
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
		string signature = string.Join("|", members.Select((PartyMember m) => $"{m.Id}:{m.Ready}:{m.Name}:{m.ModVersion}:{m.Color}")) + "|" + owner + "|" + SteamParty.HostInfo + "|" + state + "|" + session + "|" + _shotsHeader + "|" + (SteamParty.HostShots?.Count ?? -1) + "|" + _saveTeams;
		if (signature != _lastSignature)
		{
			_lastSignature = signature;
			SteamFriends.SetRichPresence("status", $"TABMP party ({members.Count}/{Config.MaxPlayers})");
			SteamParty.RaiseChanged();
		}
		if (SteamParty.CurrentLaunch != null && owner != SteamService.MyId && session != SeenSession)
		{
			SeenSession = session;
			SteamParty.RaiseLaunch(SteamParty.CurrentLaunch);
		}
	}
}
