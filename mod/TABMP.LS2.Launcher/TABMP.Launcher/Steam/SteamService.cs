using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Steamworks;

namespace TABMP.Launcher.Steam;

/// <summary>A Steam avatar as BGRA32 pixels (stride Width * 4), ready for a WPF BitmapSource.</summary>
public sealed class AvatarImage
{
	public int Width;

	public int Height;

	public byte[] Bgra;
}

public enum FriendStatus
{
	Offline,
	Online,
	Away,
	InThisGame
}

public sealed class SteamFriend
{
	public ulong Id;

	public string Name;

	public FriendStatus Status;
}

/// <summary>
/// The launcher's connection to Steam (Steam build of the game only). It uses the game's own Steamworks.NET (taken out
/// of TheyAreBillions.exe, the same way the mod takes out the engine) and the game's native CSteamworks.dll /
/// steam_api64.dll, with the game's app id, so Steam sees the player as playing They Are Billions.
/// <para>Steam callbacks are registered natively (Steamworks.NET 10), so they run whenever anyone in the process calls
/// SteamAPI_RunCallbacks: the launcher window pumps them (<see cref="Pump"/>) and, once the game runs, the game does.
/// Handlers therefore only queue work; <see cref="Pump"/> raises the events on the launcher's UI thread. The P2P session
/// accept for the tunnel is done right in its handler, so it also works while the game pumps.</para>
/// <para>This class's public members never touch Steamworks types themselves (<see cref="SteamNative"/> does): a method
/// that mentions them can't even be compiled when Steamworks.NET isn't available (the GOG build). Under Mono (Wine /
/// Proton) that includes the field types of the classes a method calls into, so those classes keep no Steamworks-typed
/// fields (see SteamPartyNative.Calls).</para>
/// </summary>
public static class SteamService
{
	public const uint AppId = 644930u;

	private static bool _tried;

	private static volatile bool _pumping;

	internal static string GameExe;

	private static readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

	public static bool Available { get; private set; }

	public static string UnavailableReason { get; private set; } = "Steam hasn't been started yet.";

	public static ulong MyId { get; internal set; }

	public static string MyName { get; internal set; } = "";

	/// <summary>A lobby from "+connect_lobby &lt;id&gt;" on the command line (Steam starts the game with it when an invite is accepted).</summary>
	public static ulong StartupLobby { get; set; }

	public static event Action<ulong> AvatarLoaded;

	public static event Action<ulong> PersonaChanged;

	public static event Action<ulong> JoinLobbyRequested;

	internal static void RaiseAvatarLoaded(ulong id)
	{
		AvatarLoaded?.Invoke(id);
	}

	internal static void RaisePersonaChanged(ulong id)
	{
		PersonaChanged?.Invoke(id);
	}

	internal static void RaiseJoinLobbyRequested(ulong lobby)
	{
		JoinLobbyRequested?.Invoke(lobby);
	}

	/// <summary>A friend invited this player to their party: (who, lobby).</summary>
	public static event Action<ulong, ulong> InviteReceived;

	internal static void RaiseInviteReceived(ulong from, ulong lobby)
	{
		InviteReceived?.Invoke(from, lobby);
	}

	/// <summary>The game's AppDomain once it runs (invites go to the mod there, see TABMP.MP.InviteCard).</summary>
	public static AppDomain GameDomain;

	/// <summary>The launcher window pumps Steam (false once the game does).</summary>
	internal static bool Pumping => _pumping;

	[DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
	private static extern IntPtr LoadLibrary(string path);

	/// <summary>Connects to Steam once. False (with <see cref="UnavailableReason"/>) for the GOG build, without Steam, etc.</summary>
	public static bool TryInit(string gameDir)
	{
		if (_tried)
		{
			return Available;
		}
		_tried = true;
		try
		{
			if (string.IsNullOrEmpty(gameDir))
			{
				return Fail("The game folder isn't set.");
			}
			GameExe = Path.Combine(gameDir, "TheyAreBillions.exe");
			string steamApi = Path.Combine(gameDir, "steam_api64.dll");
			string cSteamworks = Path.Combine(gameDir, "CSteamworks.dll");
			if (!File.Exists(GameExe))
			{
				return Fail("TheyAreBillions.exe isn't in the game folder.");
			}
			GameBuild build = ModInfo.BuildFor(Md5(GameExe));
			if (build == null)
			{
				return Fail("This game build isn't supported by TABMP.");
			}
			if (!build.IsSteam || !File.Exists(steamApi) || !File.Exists(cSteamworks))
			{
				return Fail("Steam parties need the Steam version of the game (this is the " + build.Name + " build). Use direct connect.");
			}
			ModInfo.Build = build;
			if (!_resolverAdded)
			{
				_resolverAdded = true;
				AppDomain.CurrentDomain.AssemblyResolve += ResolveSteamworks;
			}
			// the game's native Steam libraries, loaded by full path so Steamworks.NET's DllImport("CSteamworks") finds them
			if (LoadLibrary(steamApi) == IntPtr.Zero || LoadLibrary(cSteamworks) == IntPtr.Zero)
			{
				return Fail("Couldn't load the game's Steam libraries (error " + Marshal.GetLastWin32Error() + ").");
			}
			Environment.SetEnvironmentVariable("SteamAppId", AppId.ToString());
			Environment.SetEnvironmentVariable("SteamGameId", AppId.ToString());
			string why = SteamNative.Init();
			if (why != null)
			{
				return Fail(why);
			}
			Available = true;
			_pumping = true;
			UnavailableReason = null;
			LauncherLog.Info($"Steam: connected as {MyName} ({MyId})");
			return true;
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam: starting failed", ex);
			return Fail("Steam couldn't be started: " + ex.Message);
		}
	}

	private static bool Fail(string why)
	{
		UnavailableReason = why;
		Available = false;
		LauncherLog.Info("Steam: not available - " + why);
		return false;
	}

	private static bool _resolverAdded;

	/// <summary>Steam still runs (true without a connection: nothing to check).</summary>
	public static bool SteamAlive() => !Available || !_pumping || SteamNative.IsSteamRunning();

	/// <summary>
	/// Steam was closed (or ended) under the launcher: lets go of it (SteamAPI_Shutdown) - a process still connected
	/// to the old Steam keeps a new one from signing in - and forgets the party. <see cref="TryInit"/> connects again.
	/// </summary>
	public static void Lost()
	{
		if (!Available)
		{
			return;
		}
		LauncherLog.Warn("Steam: Steam was closed - letting go of it");
		StopPumping();
		SteamPartyNative.Forget();
		SteamNative.Shutdown();
		Available = false;
		_tried = false;
		UnavailableReason = "Steam was closed. Start Steam again (and sign in), then press Retry.";
		SteamParty.RaiseChanged();
	}

	private static Assembly ResolveSteamworks(object sender, ResolveEventArgs args)
	{
		if (!string.Equals(new AssemblyName(args.Name).Name, "Steamworks.NET", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}
		try
		{
			Assembly assembly = Assembly.Load(Embedded.ExtractFrom(GameExe, "STEAMWORKS.NET"));
			LauncherLog.Info("Steam: loaded the game's " + assembly.FullName);
			return assembly;
		}
		catch (Exception ex)
		{
			LauncherLog.Error("Steam: the game's Steamworks.NET couldn't be loaded", ex);
			return null;
		}
	}

	/// <summary>Queues work for the next <see cref="Pump"/> (the launcher's UI thread). Dropped once the game runs.</summary>
	internal static void Post(Action a)
	{
		if (_pumping)
		{
			_queue.Enqueue(a);
		}
	}

	/// <summary>Runs Steam's callbacks and the queued work; called by the launcher window's timer (~30 Hz).</summary>
	public static void Pump()
	{
		if (!Available || !_pumping)
		{
			return;
		}
		SteamNative.RunCallbacks();
		while (_queue.TryDequeue(out var a))
		{
			try
			{
				a();
			}
			catch (Exception ex)
			{
				LauncherLog.Error("Steam: a handler failed", ex);
			}
		}
		SteamParty.Tick();
	}

	/// <summary>The game is about to start: it pumps Steam from now on (two threads must never run the callbacks at once).</summary>
	public static void StopPumping()
	{
		_pumping = false;
		while (_queue.TryDequeue(out _))
		{
		}
	}

	public static string NameOf(ulong id)
	{
		if (!Available || id == 0)
		{
			return "";
		}
		return id == MyId ? MyName : SteamNative.NameOf(id);
	}

	/// <summary>A player's large avatar, or null while Steam is still fetching it (<see cref="AvatarLoaded"/> follows).</summary>
	public static AvatarImage Avatar(ulong id)
	{
		if (!Available || id == 0)
		{
			return null;
		}
		return SteamNative.Avatar(id);
	}

	/// <summary>The Steam friends list: friends in this game first, then online / away, then offline; by name.</summary>
	public static IReadOnlyList<SteamFriend> Friends()
	{
		if (!Available)
		{
			return new List<SteamFriend>();
		}
		return SteamNative.Friends();
	}

	private static string Md5(string path)
	{
		using MD5 md5 = MD5.Create();
		using FileStream s = File.OpenRead(path);
		return string.Concat(md5.ComputeHash(s).Select((byte b) => b.ToString("x2")));
	}
}

/// <summary>Everything that touches Steamworks.NET for <see cref="SteamService"/> (only called once Steam is available).</summary>
internal static class SteamNative
{
	private static readonly Dictionary<ulong, AvatarImage> _avatars = new Dictionary<ulong, AvatarImage>();

	/// <summary>Callbacks are kept here: a collected Callback&lt;T&gt; would leave Steam calling freed memory.</summary>
	private static readonly List<IDisposable> _keep = new List<IDisposable>();

	/// <summary>Starts Steam; returns why it can't, or null.</summary>
	public static string Init()
	{
		if (!SteamAPI.Init())
		{
			return "Steam isn't running, or this Steam account doesn't own They Are Billions. Start Steam and try again, or use direct connect.";
		}
		SteamService.MyId = SteamUser.GetSteamID().m_SteamID;
		SteamService.MyName = SteamFriends.GetPersonaName() ?? "";
		_keep.Add(Callback<PersonaStateChange_t>.Create(delegate(PersonaStateChange_t p)
		{
			ulong id = p.m_ulSteamID;
			SteamService.Post(delegate
			{
				if (id == SteamService.MyId)
				{
					SteamService.MyName = SteamFriends.GetPersonaName() ?? SteamService.MyName;
				}
				lock (_avatars)
				{
					if (_avatars.TryGetValue(id, out var a) && a == null)
					{
						_avatars.Remove(id);   // no avatar yet: ask again next time
					}
				}
				SteamService.RaisePersonaChanged(id);
			});
		}));
		_keep.Add(Callback<AvatarImageLoaded_t>.Create(delegate(AvatarImageLoaded_t p)
		{
			ulong id = p.m_steamID.m_SteamID;
			int image = p.m_iImage;
			SteamService.Post(delegate
			{
				AvatarImage img = Load(image);
				if (img != null)
				{
					lock (_avatars)
					{
						_avatars[id] = img;
					}
					SteamService.RaiseAvatarLoaded(id);
				}
			});
		}));
		_keep.Add(Callback<GameLobbyJoinRequested_t>.Create(delegate(GameLobbyJoinRequested_t p)
		{
			ulong lobby = p.m_steamIDLobby.m_SteamID;
			LauncherLog.Info($"Steam: join requested for lobby {lobby}");
			SteamService.Post(delegate
			{
				SteamService.RaiseJoinLobbyRequested(lobby);
			});
		}));
		_keep.Add(Callback<GameRichPresenceJoinRequested_t>.Create(delegate(GameRichPresenceJoinRequested_t p)
		{
			ulong lobby = SteamLaunch.LobbyFromConnect(p.m_rgchConnect);
			if (lobby != 0)
			{
				LauncherLog.Info($"Steam: join requested through a friend's game ({lobby})");
				SteamService.Post(delegate
				{
					SteamService.RaiseJoinLobbyRequested(lobby);
				});
			}
		}));
		// a friend invited this player to their lobby (the Steam chat shows it too; the launcher shows a card to join)
		_keep.Add(Callback<LobbyInvite_t>.Create(delegate(LobbyInvite_t p)
		{
			ulong from = p.m_ulSteamIDUser;
			ulong lobby = p.m_ulSteamIDLobby;
			if (p.m_ulGameID != 0 && new CGameID(p.m_ulGameID).AppID().m_AppId != SteamService.AppId)
			{
				return;
			}
			LauncherLog.Info($"Steam: invite from {from} to lobby {lobby}");
			// while the game runs (it pumps the callbacks) the mod shows the invite in the game
			AppDomain game = SteamService.GameDomain;
			if (!SteamService.Pumping && game != null)
			{
				try
				{
					game.SetData("TABMP.SteamInvite", lobby + "|" + (SteamFriends.GetFriendPersonaName(new CSteamID(from)) ?? ""));
				}
				catch (Exception ex)
				{
					LauncherLog.Warn("Steam: the invite couldn't be passed to the game: " + ex.Message);
				}
				return;
			}
			SteamService.Post(delegate
			{
				SteamService.RaiseInviteReceived(from, lobby);
			});
		}));
		SteamPartyNative.Install(_keep);
		SteamTunnelNative.Install(_keep);
		return null;
	}

	public static void RunCallbacks()
	{
		try
		{
			SteamAPI.RunCallbacks();
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Steam: running callbacks failed: " + ex.Message);
		}
	}

	public static bool IsSteamRunning()
	{
		try
		{
			return SteamAPI.IsSteamRunning();
		}
		catch
		{
			return false;
		}
	}

	/// <summary>Drops the callbacks and the connection (<see cref="SteamService.Lost"/>); <see cref="Init"/> can start again.</summary>
	public static void Shutdown()
	{
		foreach (IDisposable d in _keep)
		{
			try
			{
				d.Dispose();
			}
			catch
			{
			}
		}
		_keep.Clear();
		lock (_avatars)
		{
			_avatars.Clear();
		}
		try
		{
			SteamAPI.Shutdown();
		}
		catch (Exception ex)
		{
			LauncherLog.Warn("Steam: letting go failed: " + ex.Message);
		}
	}

	public static string NameOf(ulong id)
	{
		return SteamFriends.GetFriendPersonaName(new CSteamID(id)) ?? "";
	}

	public static AvatarImage Avatar(ulong id)
	{
		lock (_avatars)
		{
			if (_avatars.TryGetValue(id, out var cached))
			{
				return cached;
			}
		}
		CSteamID sid = new CSteamID(id);
		int handle = SteamFriends.GetLargeFriendAvatar(sid);
		AvatarImage img = null;
		if (handle > 0)
		{
			img = Load(handle);
		}
		else if (handle == 0)
		{
			// Steam doesn't know this user's avatar yet (not a friend): ask - PersonaChanged follows
			SteamFriends.RequestUserInformation(sid, false);
		}
		// -1: Steam is loading it; AvatarImageLoaded follows
		lock (_avatars)
		{
			_avatars[id] = img;
		}
		return img;
	}

	private static AvatarImage Load(int handle)
	{
		if (handle <= 0 || !SteamUtils.GetImageSize(handle, out var w, out var h) || w == 0 || h == 0 || w > 1024 || h > 1024)
		{
			return null;
		}
		byte[] px = new byte[w * h * 4];
		if (!SteamUtils.GetImageRGBA(handle, px, px.Length))
		{
			return null;
		}
		for (int i = 0; i < px.Length; i += 4)
		{
			byte r = px[i];
			px[i] = px[i + 2];
			px[i + 2] = r;
		}
		return new AvatarImage
		{
			Width = (int)w,
			Height = (int)h,
			Bgra = px
		};
	}

	public static IReadOnlyList<SteamFriend> Friends()
	{
		List<SteamFriend> list = new List<SteamFriend>();
		int n = SteamFriends.GetFriendCount(EFriendFlags.k_EFriendFlagImmediate);
		for (int i = 0; i < n; i++)
		{
			CSteamID id = SteamFriends.GetFriendByIndex(i, EFriendFlags.k_EFriendFlagImmediate);
			FriendStatus status = SteamFriends.GetFriendPersonaState(id) switch
			{
				EPersonaState.k_EPersonaStateOffline => FriendStatus.Offline,
				EPersonaState.k_EPersonaStateAway => FriendStatus.Away,
				EPersonaState.k_EPersonaStateSnooze => FriendStatus.Away,
				EPersonaState.k_EPersonaStateBusy => FriendStatus.Away,
				_ => FriendStatus.Online,
			};
			if (status != FriendStatus.Offline && SteamFriends.GetFriendGamePlayed(id, out var game) && game.m_gameID.AppID().m_AppId == SteamService.AppId)
			{
				status = FriendStatus.InThisGame;
			}
			list.Add(new SteamFriend
			{
				Id = id.m_SteamID,
				Name = SteamFriends.GetFriendPersonaName(id) ?? "",
				Status = status
			});
		}
		return list.OrderBy((SteamFriend f) => f.Status switch
		{
			FriendStatus.InThisGame => 0,
			FriendStatus.Online => 1,
			FriendStatus.Away => 2,
			_ => 3,
		}).ThenBy((SteamFriend f) => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
	}
}
