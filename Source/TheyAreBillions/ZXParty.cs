using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using DXVision;
using Steamworks;

internal static partial class ZXParty
{
	internal enum Phase
	{
		Idle, Creating, Joining, Hosting, Connecting, Connected, Ready, Starting, Playing
	}

	// One reliable host link per guest. The host authenticates and relays sealed
	// inputs, not world state. Game frames cannot overtake the start commit.
	private enum Message : byte
	{
		Stage, PickColor, Ready, ReadyMask, Start, Ack, Commit, Heartbeat, Game, Desync, Bundle, SaveChunk,
		Hello, Probe, Echo, Signal, Resync, Hold, ActorSample, Held, History, Stored, Resume, Benchmark
	}

	private const int Channel = 24;
	private const int HeaderSize = sizeof(ulong) + 2 + sizeof(int); // lobby, type, relay seat, epoch
	private const int MaxPacket = HeaderSize + CoopRelay.MaxPayload;
	private static CoopRelay _relay;
	private const int SetupTimeout = 30000;
	private const string VersionKey = "tab-coop";
	private static readonly string Version = "9/" + typeof(ZXParty).Module.ModuleVersionId.ToString("N");
	private static readonly Stopwatch Clock = Stopwatch.StartNew();
 	private static CallResult<LobbyCreated_t> _created;
 	private static CallResult<LobbyEnter_t> _entered;
	private static IDisposable[] _callbacks;
	private static CSteamID _invitation;
	private static CSteamID _lobby;
	private static CSteamID _self;
	private static readonly CSteamID[] Players = new CSteamID[CoopSetup.MaxPlayers];
	private static readonly CSteamID[] Members = new CSteamID[CoopSetup.MaxPlayers];
	private static readonly string[] Names = new string[CoopSetup.MaxPlayers];
	private static readonly long[] LastReceived = new long[CoopSetup.MaxPlayers];
	private static readonly int[] Scores = new int[CoopSetup.MaxPlayers];
	private static int _ready, _acks;
	private static int GuestMask => (1 << PlayerCount) - 2;
	private static string _error;
	private static string _disconnect;
	private static long _deadline;
	private static long _checkMembersAt;
	private static long _heartbeatAt;
	private static readonly Random Rolls = new Random();
	internal static CoopSetup Setup { get; private set; }
	internal static bool FullPreview { get; private set; }
	internal static bool CanSetPreview => State == Phase.Idle ? InvitedBy == null : IsHost && Staging && !Recovering;
	internal static int RollSeed() => Rolls.Next(1, int.MaxValue);
	private static byte[] _outgoing = new byte[256];
	private static byte[] _incoming = new byte[256];

	internal static Phase State { get; private set; }
	internal static bool IsHost { get; private set; }
	internal static bool Playing => State == Phase.Playing;
	internal static bool JoinRequested { get; private set; }
	internal static string InvitedBy { get; private set; }
	internal static int PlayerCount { get; private set; } = 1;
	internal static byte LocalLink { get; private set; }
	internal static int RosterRevision { get; private set; }
	internal static bool CanInvite => IsHost && Resume == null && PlayerCount < CoopSetup.MaxPlayers && Staging;
	internal static bool CanStart => IsHost && Setup != null && !PickingColor &&
		(PlayerCount == 1 ? State == Phase.Hosting : State == Phase.Ready && _ready == GuestMask);
	internal static bool IsReady(byte seat) => seat < PlayerCount && (seat == HostSeat || (_ready & (1 << Seats.Link(seat))) != 0);
	internal static string PlayerName(byte seat) => Names[Seats.Link(seat)];
	internal static CSteamID PlayerId(byte seat)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return CSteamID.Nil;
#endif
		return Players[Seats.Link(seat)];
	}
	private static bool Staging => State == Phase.Hosting || State == Phase.Connected || State == Phase.Ready;

	// Scores follow Steam links, not colors or a loaded save's colony order.
	internal static int CpuScore(byte colony) => Scores[Seats.Link(colony)];

	internal static (int Size, int Population, CoopDistribution Distribution)? Recommendation(out int tested, out byte lowest)
	{
		var pick = CoopPerformance.Recommend(Scores, PlayerCount, out tested, out byte link);
		lowest = Seats.Colony(link);
		return pick;
	}

	internal static void ReportScore(int score)
	{
		Scores[LocalLink] = score;
		RosterRevision++;
		if (Staging && PlayerCount > 1) SendControl(Message.Benchmark, score);
	}

	private static void ReceiveScore(byte link, byte tag, int score)
	{
		if (!Staging || !CoopPerformance.ValidScore(score)) return;
		// Only the host may identify another player. Never trust a guest's seat tag.
		if (IsHost ? tag != 0 : tag >= PlayerCount || tag == LocalLink) return;
		byte sender = IsHost ? link : tag;
		if (Scores[sender] == score) return;
		Scores[sender] = score;
		RosterRevision++;
		if (!IsHost || PlayerCount <= 2) return;
		int length = PreparePacket(Message.Benchmark, null, score, sender);
		if (!Dispatch(_outgoing, length, link)) Fail("Could not share the party scores.");
	}
 
	private static readonly (string Name, Color Ink)[] Palette =
	{
		("Gold", Color.FromArgb(255, 211, 49)), ("Sky", Color.FromArgb(57, 193, 255)),
		("Lime", Color.FromArgb(158, 239, 61)), ("Violet", Color.FromArgb(179, 119, 255)),
		("Rose", Color.FromArgb(255, 103, 182)), ("Mint", Color.FromArgb(46, 240, 181))
	};
	// One byte per seat, published atomically for the map preview worker.
	private const int DefaultColors = 0x03020100;
	internal static int Colors { get; private set; } = DefaultColors;
	internal static bool PickingColor { get; private set; }
	private static int _lobbyRevision;
	private static int ColorIndex(int colony) => (Colors >> (8 * colony)) & 255;
	internal static Color ColorFor(byte colony) => Palette[ColorIndex(colony)].Ink;
	internal static string ColorName(byte colony) => Palette[ColorIndex(colony)].Name;
	internal static bool CanPickColor => !PickingColor && Resume == null && !ReceivingSave &&
		(State == Phase.Idle && InvitedBy == null || Setup != null && Staging);

	private static bool Taken(byte seat, int color)
	{
		for (int i = 0; i < PlayerCount; i++)
			if (i != seat && ColorIndex(i) == color) return true;
		return false;
	}

	private static void SetColor(int seat, int color)
	{
		int shift = 8 * seat;
		int result = (Colors & ~(255 << shift)) | (color << shift);
		// Empty slots don't reserve colors. Swap their defaults if needed.
		for (int i = PlayerCount; i < CoopSetup.MaxPlayers; i++)
			if (ColorIndex(i) == color)
				result = (result & ~(255 << (8 * i))) | (ColorIndex(seat) << (8 * i));
		Colors = result;
	}

	internal static void CycleColor(int step)
	{
		if (!CanPickColor) return;
		int next = ColorIndex(LocalSeat);
		do { next = (next + step + Palette.Length) % Palette.Length; }
		while (Taken(LocalSeat, next));
		if (State != Phase.Idle && !IsHost)
		{
			State = Phase.Connected;
			PickingColor = true;
			SendControl(Message.PickColor, next);
			return;
		}
		SetColor(0, next);
		if (PlayerCount > 1) PublishStage();
	}

	internal static void Initialize()
	{
		if (_callbacks != null)
		{
			return;
		}
		// Steamworks.NET callbacks must stay rooted for the lifetime of the Steam client.
		_created = CallResult<LobbyCreated_t>.Create(OnCreated);
		_entered = CallResult<LobbyEnter_t>.Create(OnEntered);
		_callbacks = new IDisposable[]
		{
			Callback<GameLobbyJoinRequested_t>.Create(request => InviteReceived(request.m_steamIDLobby, request.m_steamIDFriend, true)),
			Callback<LobbyInvite_t>.Create(invite =>
			{
				if (invite.m_ulGameID == SteamUtils.GetAppID().m_AppId)
				{
					InviteReceived(new CSteamID(invite.m_ulSteamIDLobby), new CSteamID(invite.m_ulSteamIDUser), false);
				}
			}),
			Callback<LobbyChatUpdate_t>.Create(OnMemberChanged),
			Callback<PersonaStateChange_t>.Create(change =>
			{
				if (!Staging || (change.m_nChangeFlags & EPersonaChange.k_EPersonaChangeName) == 0) return;
				int seat = Array.IndexOf(Players, new CSteamID(change.m_ulSteamID), 0, PlayerCount);
				if (seat < 0) return;
				Names[seat] = SteamFriends.GetFriendPersonaName(Players[seat]);
				RosterRevision++;
			}),
			Callback<LobbyKicked_t>.Create(kick =>
			{
				if (kick.m_ulSteamIDLobby == _lobby.m_SteamID)
				{
					_disconnect = "You were removed from the Steam lobby.";
				}
			}),
			Callback<P2PSessionRequest_t>.Create(request =>
			{
				int link = Link(request.m_steamIDRemote);
				if (link >= 0 && !SteamNetworking.AcceptP2PSessionWithUser(request.m_steamIDRemote))
				{
					if (Playing) lostLinks |= 1 << link;
					else _disconnect = "Steam could not accept a party connection.";
				}
			}),
			Callback<P2PSessionConnectFail_t>.Create(failure =>
			{
				int link = Link(failure.m_steamIDRemote);
				if (link < 0) return;
				if (Playing) lostLinks |= 1 << link;
				else _disconnect = "Steam lost a party connection (error " + failure.m_eP2PSessionError + ").";
			}),
			Callback<SteamServersDisconnected_t>.Create(delegate { _disconnect = "Disconnected from Steam."; })
		};

		string[] args = Environment.GetCommandLineArgs();
		for (int i = 1; i + 1 < args.Length; i++)
		{
			if (args[i] == "+connect_lobby" && ulong.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong id))
			{
				InviteReceived(new CSteamID(id), CSteamID.Nil, true);
				break;
			}
		}
	}

	private static void InviteReceived(CSteamID lobby, CSteamID friend, bool accepted)
	{
 		if (!lobby.IsValid() || !lobby.IsLobby() || (JoinRequested && !accepted))
 		{
 			return;
 		}
		if (accepted && lobby != _lobby)
		{
			// Replace an empty lobby or a join still in progress, never a party with other players.
			if (State == Phase.Hosting || State == Phase.Creating || !Recovering &&
				(State == Phase.Connecting || State == Phase.Joining && lobby != _invitation)) Leave();
			else if (Staging || State == Phase.Starting) _error = "Leave this party before accepting another invitation.";
		}
 		if (State != Phase.Idle)
 		{
 			return;
 		}
		_invitation = lobby;
		InvitedBy = friend == CSteamID.Nil ? "Steam" : SteamFriends.GetFriendPersonaName(friend);
		// A notification alone is not consent to join. Only a Steam acceptance or a menu click joins.
		JoinRequested = accepted;
	}

	internal static void OpenLobby(CoopSetup draft)
	{
		if (State != Phase.Idle)
		{
			return;
		}
		JoinRequested = false;
		if (_callbacks == null || !SteamUser.BLoggedOn())
		{
			Fail("Sign in to Steam before playing multiplayer.");
			return;
		}
		if (!DXPhysicWorld.SupportsNetworkPhysics)
		{
			Fail("Unsupported physics library. Verify the 64-bit game in Steam and reinstall the co-op patch.");
			return;
		}
 		if (_created.IsActive() || _entered.IsActive())
		{
			_error = "The previous Steam request is still finishing. Please try again.";
			return;
		}
		_deadline = Clock.ElapsedMilliseconds + SetupTimeout;
		IsHost = _invitation == CSteamID.Nil;
		_lobbyRevision = 0;
		Setup = IsHost ? draft : null;
		if (!IsHost) FullPreview = false;
		State = IsHost ? Phase.Creating : Phase.Joining;
		SteamAPICall_t call = IsHost ? SteamMatchmaking.CreateLobby(ELobbyType.k_ELobbyTypePrivate, CoopSetup.MaxPlayers) : SteamMatchmaking.JoinLobby(_invitation);
		if (call == SteamAPICall_t.Invalid)
		{
			Fail("Steam could not open the lobby.");
		}
		else if (IsHost)
		{
 			_created.Set(call);
		}
		else
		{
 			_entered.Set(call);
		}
	}

	private static void OnCreated(LobbyCreated_t result, bool failed)
	{
		if (failed || result.m_eResult != EResult.k_EResultOK)
		{
			if (State == Phase.Creating)
			{
				Fail("Steam could not create a private lobby.");
			}
			return;
		}
		CSteamID lobby = new CSteamID(result.m_ulSteamIDLobby);
		if (State != Phase.Creating)
		{
			SteamMatchmaking.LeaveLobby(lobby);
			return;
		}
		_lobby = lobby;
		if (!SteamMatchmaking.SetLobbyData(lobby, VersionKey, Version))
		{
			Fail("Steam could not configure the lobby.");
			return;
		}
		var self = SteamUser.GetSteamID();
		BeginParty(self, self);
	}

	private static void OnEntered(LobbyEnter_t result, bool failed)
	{
		if (failed || result.m_EChatRoomEnterResponse != (uint)EChatRoomEnterResponse.k_EChatRoomEnterResponseSuccess)
		{
			if (State == Phase.Joining)
			{
				Fail("Could not join. The lobby may be full or the invitation may have expired.");
			}
			return;
		}
		CSteamID lobby = new CSteamID(result.m_ulSteamIDLobby);
		if (State != Phase.Joining || lobby != _invitation)
		{
			SteamMatchmaking.LeaveLobby(lobby);
			return;
		}
		_lobby = lobby;
		if (SteamMatchmaking.GetLobbyData(lobby, VersionKey) != Version || SteamMatchmaking.GetLobbyMemberLimit(lobby) != CoopSetup.MaxPlayers)
		{
			Fail("Incompatible lobby. All players must use the same co-op version.");
			return;
		}
		var self = SteamUser.GetSteamID();
		string reserved = SteamMatchmaking.GetLobbyData(lobby, ReservedKey);
		if (!string.IsNullOrEmpty(reserved) && !reserved.Contains("," + self.m_SteamID + ","))
		{
			Fail("This match is reserved for its original Steam players.");
			return;
		}
		BeginParty(self, SteamMatchmaking.GetLobbyOwner(lobby));
	}

 	internal static void OpenInviteDialog()
 	{
		if (CanInvite) SteamFriends.ActivateGameOverlayInviteDialog(_lobby);
 	}
 
 	internal static bool Invite(CSteamID friend)
 	{
		return CanInvite && SteamMatchmaking.InviteUserToLobby(_lobby, friend);
 	}

	private static void BeginParty(CSteamID self, CSteamID owner)
	{
		if (!owner.IsValid() || !owner.BIndividualAccount() || IsHost != (owner == self))
		{
			Fail("The lobby owner changed.");
			return;
		}
		_self = self;
		long now = Clock.ElapsedMilliseconds;
		SetMember(0, owner, now);
		State = IsHost ? Phase.Hosting : Phase.Connecting;
		_checkMembersAt = 0;
		_heartbeatAt = now + 5000;
		_deadline = now + SetupTimeout;
		RosterRevision++;
		if (!IsHost) SendControl(Message.Hello);
	}

	private static void SetMember(int seat, CSteamID id, long now)
	{
		if (Players[seat] == id) return;
		Players[seat] = id;
		LastReceived[seat] = now;
#if COLONY_CHECK
		if (ZXCoop.CheckRequested)
		{
			Names[seat] = id == CSteamID.Nil ? null : "Local colony " + (seat + 1);
			return;
		}
#endif
		Names[seat] = id == CSteamID.Nil ? null : SteamFriends.GetFriendPersonaName(id);
	}

	private static int Link(CSteamID id)
	{
		if (id == CSteamID.Nil) return -1;
		if (!IsHost) return id == Players[0] ? 0 : -1;
		for (int i = 1; i < PlayerCount; i++)
			if (id == Players[i]) return i;
		return -1;
	}

	private static void OnMemberChanged(LobbyChatUpdate_t update)
	{
		if (update.m_ulSteamIDLobby != _lobby.m_SteamID) return;
		_checkMembersAt = 0;
		if ((update.m_rgfChatMemberStateChange & ~(uint)EChatMemberStateChange.k_EChatMemberStateChangeEntered) == 0) return;
		var gone = new CSteamID(update.m_ulSteamIDUserChanged);
		if (gone == _self || gone == Players[0])
			_disconnect = "You or the host left the Steam lobby.";
		else if (Playing && IsHost)
		{
			int link = Link(gone);
			if (link > 0) lostLinks |= 1 << link;
		}
	}

	private static void CheckMembers(long now)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested)
		{
			if (Playing) CheckReturningMembers(CheckCount, now);
			else SyncRoster(CheckCount, now);
			return;
		}
#endif
		_checkMembersAt = now + 1000;
		int count = SteamMatchmaking.GetNumLobbyMembers(_lobby);
		if (!SteamUser.BLoggedOn() || SteamMatchmaking.GetLobbyOwner(_lobby) != Players[0] || count < 1 || count > CoopSetup.MaxPlayers)
		{
			Fail("The Steam lobby is no longer available.");
			return;
		}
		for (int i = 0; i < count; i++)
		{
			var id = SteamMatchmaking.GetLobbyMemberByIndex(_lobby, i);
			if (!id.IsValid() || !id.BIndividualAccount() || Array.IndexOf(Members, id, 0, i) >= 0)
			{
				Fail("Invalid Steam lobby roster.");
				return;
			}
			Members[i] = id;
		}
		if (Array.IndexOf(Members, _self, 0, count) < 0 || Array.IndexOf(Members, Players[0], 0, count) < 0)
		{
			Fail("You or the host left the Steam lobby.");
			return;
		}
		if (!IsHost) return;
		if (Playing) CheckReturningMembers(count, now);
		else SyncRoster(count, now);
	}

	// Steam's enumeration order isn't a seat assignment. Retain occupied slots
	// and their colors; only move the last player into a vacated slot.
	private static void SyncRoster(int count, long now)
	{
		// A pending invite may land after the host picked a save. Return to
		// normal link-order colors before filling or vacating any slot.
		if (Resume != null)
		{
			bool intact = count == PlayerCount;
			for (int i = 0; intact && i < count; i++)
				intact = Array.IndexOf(Members, Players[i], 0, count) >= 0;
			if (!intact) RestoreDraft();
		}
		bool changed = false;
		for (int i = PlayerCount - 1; i > 0; i--)
		{
			if (Array.IndexOf(Members, Players[i], 0, count) >= 0) continue;
			CloseLink(Players[i]);
			int last = --PlayerCount;
			if (i != last)
			{
				SetColor(i, ColorIndex(last));
				Players[i] = Players[last];
				Names[i] = Names[last];
				LastReceived[i] = LastReceived[last];
				Scores[i] = Scores[last];
			}
			Scores[last] = 0;
			SetMember(last, CSteamID.Nil, now);
			changed = true;
		}
		for (int i = 0; i < count; i++)
		{
			if (Array.IndexOf(Players, Members[i], 0, PlayerCount) >= 0) continue;
			SetMember(PlayerCount++, Members[i], now);
			changed = true;
		}
		if (changed) PublishStage();
	}

	internal static void Configure(CoopSetup setup)
	{
		if (!IsHost || Setup == null || Resume != null || setup.Revision != Setup.Revision + 1 || !Staging)
			throw new InvalidOperationException("Only the host can change a staged map.");
		Setup = setup;
		PublishStage();
	}

	// Lobby presentation only: not a seed input, simulation reveal or save rule.
	internal static void TogglePreview()
	{
		if (!CanSetPreview) return;
		FullPreview = !FullPreview;
		if (IsHost) PublishStage();
		else RosterRevision++;
	}

	private static bool Joinable(bool enabled)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return SetCheckAccess(enabled);
#endif
		if (SteamMatchmaking.SetLobbyJoinable(_lobby, enabled)) return true;
		Fail("Steam could not change party access.");
		return false;
	}

	// A single revision covers membership, seat order, palette and map. A ready
	// click from the previous snapshot may cross this broadcast in flight.
	private static void PublishStage(byte colorReply = 0)
	{
		if (State == Phase.Starting && !Joinable(true)) return;
		_ready = _acks = 0;
		_lobbyRevision++;
		transferOffset = 0;
		RosterRevision++;
		State = PlayerCount == 1 ? Phase.Hosting : Phase.Connected;
		if (PlayerCount == 1) return;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(_lobbyRevision);
		writer.Write(Colors);
		writer.Write(Resume?.Data.Length ?? 0);
		writer.Write(Setup.Encode());
		writer.Write(FullPreview);
		for (int i = 0; i < PlayerCount; i++)
		{
			writer.Write(Players[i].m_SteamID);
			writer.Write(Scores[i]);
		}
		if (!SendPacket(Message.Stage, stream.ToArray(), 0, colorReply)) Fail("Could not share the party setup.");
	}

	private static bool ReadStage(byte[] data, int length, byte colorReply)
	{
		const int prefix = 3 * sizeof(int) + CoopSetup.WireSize + sizeof(byte);
		const int member = sizeof(ulong) + sizeof(int);
		int count = (length - prefix) / member;
		if (count < 2 || count > CoopSetup.MaxPlayers || length != prefix + count * member || colorReply >= count) return false;
		int revision = BitConverter.ToInt32(data, HeaderSize);
		int colors = BitConverter.ToInt32(data, HeaderSize + 4);
		int saveSize = BitConverter.ToInt32(data, HeaderSize + 8);
		byte preview = data[HeaderSize + prefix - 1];
		if (revision <= _lobbyRevision || (uint)saveSize > CoopSave.MaxBytes || preview > 1) return false;
		int used = 0;
		for (int i = 0; i < CoopSetup.MaxPlayers; i++)
		{
			int color = (colors >> (8 * i)) & 255;
			if (color >= Palette.Length || (used & (1 << color)) != 0) return false;
			used |= 1 << color;
		}
		for (int i = 0; i < count; i++)
		{
			int offset = HeaderSize + prefix + member * i;
			var id = new CSteamID(BitConverter.ToUInt64(data, offset));
			if (!CoopPerformance.ValidScore(BitConverter.ToInt32(data, offset + sizeof(ulong)))) return false;
			if (!id.IsValid() || !id.BIndividualAccount() || Array.IndexOf(Members, id, 0, i) >= 0) return false;
			Members[i] = id;
		}
		int seat = Array.IndexOf(Members, _self, 0, count);
		if (Members[0] != Players[0] || seat <= 0) return false;
		try { Setup = CoopSetup.Decode(data, HeaderSize + 12, CoopSetup.WireSize); }
		catch (InvalidDataException) { return false; }
		ResetSave();
		if (saveSize != 0) incomingSave = new byte[saveSize];
		for (int i = 1; i < CoopSetup.MaxPlayers; i++) SetMember(i, i < count ? Members[i] : CSteamID.Nil, Clock.ElapsedMilliseconds);
		// A result can cross a stage change, including a move into a vacated seat.
		int ownScore = Scores[LocalLink];
		for (int i = 0; i < count; i++)
			Scores[i] = BitConverter.ToInt32(data, HeaderSize + prefix + member * i + sizeof(ulong));
		LocalLink = (byte)seat;
		PlayerCount = count;
		Colors = colors;
		FullPreview = preview != 0;
		if (colorReply == LocalLink || ReceivingSave) PickingColor = false;
		_lobbyRevision = revision;
		_ready = 0;
		RosterRevision++;
		State = Phase.Connected;
		if (Scores[seat] != ownScore) ReportScore(ownScore);
		return true;
	}

	internal static void Ready()
	{
		if (Setup == null || PickingColor || ReceivingSave || Recovering) return;
		if (!ZXCoopWorkshop.Verify(Setup, out string error)) { Fail(error); return; }
		if (!IsHost && State == Phase.Connected)
		{
			_ready |= 1 << LocalLink;
			State = Phase.Ready;
			RosterRevision++;
			SendControl(Message.Ready, _lobbyRevision);
		}
		else if (CanStart && Joinable(false))
		{
			State = Phase.Starting;
			// An invitation may have been accepted just before the lock.
			CheckMembers(Clock.ElapsedMilliseconds);
			if (State != Phase.Starting) return;
			if (PlayerCount == 1)
			{
				// No link or acknowledgment exists for a solo host. Only release
				// the lobby after locking it and rechecking for a last-second join.
				if (_lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(_lobby);
				_lobby = CSteamID.Nil;
				State = Phase.Playing;
				return;
			}
			_deadline = Clock.ElapsedMilliseconds + SetupTimeout;
			SendControl(Message.Start, _lobbyRevision);
		}
	}

	private static CoopRelay Relay => _relay ??= new CoopRelay(PlayerCount, HeaderSize, SendBundle);

	internal static bool Send(byte[] payload)
	{
		if (!Playing || payload.Length > CoopLockstep.MaxFrameSize) return false;
		return IsHost && PlayerCount > 2 ? Relay.Accept(0, payload, 0, payload.Length) :
			SendPacket(Message.Game, payload, 0, LocalLink);
	}

	private static bool SendBundle(byte seat, byte[] packet, int size)
	{
		WriteHeader(packet, Message.Bundle, seat);
		return SendTo(seat, packet, size);
	}

	private static void WriteHeader(byte[] packet, Message type, byte tag)
	{
		for (int i = 0; i < sizeof(ulong); i++) packet[i] = (byte)(_lobby.m_SteamID >> (8 * i));
		packet[8] = (byte)type;
		packet[9] = tag;
		for (int i = 0; i < sizeof(int); i++) packet[10 + i] = (byte)(epoch >> (i * 8));
	}

	private static bool SendControl(Message message, int value = 0)
	{
		if (SendPacket(message, null, value)) return true;
		Fail("Steam could not send a lobby message.");
		return false;
	}

	private static bool SendPacket(Message type, byte[] payload, int value, byte tag = 0)
	{
		int length = PreparePacket(type, payload, value, tag);
		return Dispatch(_outgoing, length, 0);
	}

	private static void SendValue(byte link, Message type, int value, byte tag = 0)
	{
		int length = PreparePacket(type, null, value, tag);
		if (!SendTo(link, _outgoing, length)) Fail("Could not send party status.");
	}

	private static void SendOne(byte link, Message type, byte[] payload, byte tag)
	{
		int length = PreparePacket(type, payload, 0, tag);
		if (!SendTo(link, _outgoing, length)) Fail("Could not send colony status.");
	}

	private static int PreparePacket(Message type, byte[] payload, int value, byte tag)
	{
		int length = HeaderSize + (payload?.Length ?? sizeof(int));
		if (_outgoing.Length < length) _outgoing = new byte[length];
		WriteHeader(_outgoing, type, tag);
		if (payload != null) Buffer.BlockCopy(payload, 0, _outgoing, HeaderSize, payload.Length);
		else for (int i = 0; i < sizeof(int); i++) _outgoing[HeaderSize + i] = (byte)(value >> (8 * i));
		return length;
	}

	private static bool Dispatch(byte[] data, int size, byte except)
	{
		if (!IsHost) return SendTo(0, data, size);
		for (byte i = 1; i < PlayerCount; i++)
			if (i != except && !SendTo(i, data, size)) return false;
		return true;
	}

	private static bool SendTo(byte seat, byte[] data, int size)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return SendCheck(seat, data, size);
#endif
		if (SteamNetworking.SendP2PPacket(Players[seat], data, (uint)size, EP2PSend.k_EP2PSendReliable, Channel)) return true;
		if (!Playing || (Message)data[8] == Message.Resume) return false;
		// Defer recovery until the entire fixed tick is committed. A failure
		// inside a send callback must never tear the world down under the AI.
		lostLinks |= 1 << seat;
		return true;
	}

	internal static void Pump()
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return; // The check pumps its pipes on the game thread.
#endif
		// After the final turn, a player leaving must not close anyone's score screen.
		if (Playing && (PlayerCount == 1 || ZXCoop.MatchOver)) return;
		if (State == Phase.Idle)
		{
			_disconnect = null;
			return;
		}
		if (_disconnect != null)
		{
			Fail(_disconnect);
			return;
		}
		long now = Clock.ElapsedMilliseconds;
		if (_lobby != CSteamID.Nil && now >= _checkMembersAt) CheckMembers(now);
		if (!Recovering && (State == Phase.Creating || State == Phase.Joining || State == Phase.Connecting || State == Phase.Starting) && now >= _deadline)
		{
			Fail("Timed out setting up the Steam session.");
			return;
		}
		if (_lobby == CSteamID.Nil || Playing && !ZXCoop.Active) return;
		if (lostLinks != 0) Interrupted(now);
		if (State == Phase.Idle) return;
		PumpRecovery(now);
		ProbeLinks(now);
		SendSaveChunk();
		if (State == Phase.Idle) return;
		for (int i = 0; i < 128 && SteamNetworking.IsP2PPacketAvailable(out uint length, Channel); i++)
		{
			if (length > MaxPacket)
			{
				Fail("Steam packet is too large.");
				return;
			}
			if (length > _incoming.Length) _incoming = new byte[length];
			if (!SteamNetworking.ReadP2PPacket(_incoming, (uint)_incoming.Length, out uint size, out CSteamID sender, Channel)) break;
			int link = Link(sender);
			if (link < 0) continue;
			Receive((byte)link, _incoming, (int)size);
			if (State == Phase.Idle || Playing && (!ZXCoop.Active || ZXCoop.Rebuilding)) return;
		}
		if (Playing) ReadSignals();
		if (Recovering) return;
		for (int i = IsHost ? 1 : 0; i < (IsHost ? PlayerCount : 1); i++)
		{
			if (now - LastReceived[i] <= 90000) continue;
			if (Playing) lostLinks |= 1 << i;
			else Fail("Timed out waiting for " + Names[i] + ".");
			return;
		}
		if (now >= _heartbeatAt)
		{
			_heartbeatAt = now + 5000;
			SendControl(Message.Heartbeat);
		}
	}

	private static void Receive(byte link, byte[] data, int size)
	{
		if (size < HeaderSize || BitConverter.ToUInt64(data, 0) != _lobby.m_SteamID) return;
		long now = Clock.ElapsedMilliseconds;
		var type = (Message)data[8];
		byte tag = data[9];
		int length = size - HeaderSize;
		int stamp = BitConverter.ToInt32(data, 10);
		if (stamp != epoch && type != Message.Hold && type != Message.Hello) return;
		LastReceived[link] = now;
		if (type == Message.Hello && IsHost && length == sizeof(int))
		{
			if (Playing && !Recovering) RequestSync(false, true);
			else if (Playing && recovery == Recovery.Transferring) BeginFreeze(false, true);
			else if (Recovering) { replies &= ~(1 << link); retryAt = 0; }
			return;
		}
		if (type is >= Message.Hold and <= Message.Resume)
		{
			ReceiveRecovery(type, stamp, link, data, length);
			return;
		}
		if (type == Message.SaveChunk && !IsHost && link == 0 && (State == Phase.Connected || recovery == Recovery.Transferring))
		{
			ReceiveSaveChunk(data, size);
			return;
		}
		if (Recovering) return;
#if COLONY_CHECK
		if (type == Message.Signal) { ReceiveSignal(link, data, size); return; }
#endif
		if (Playing && (type == Message.Game || type == Message.Bundle))
		{
			bool bundled = !IsHost && PlayerCount > 2;
			if (bundled ? type != Message.Bundle || link != 0 || tag != LocalLink :
				type != Message.Game || tag != link)
			{
				Fail("Invalid colony sender.");
				return;
			}
			if (ZXCoop.Receive(link, data, HeaderSize, length, bundled) && IsHost && PlayerCount > 2 &&
				!Relay.Accept(link, data, HeaderSize, length))
				Fail("Steam could not forward colony input.");
			return;
		}
		if (type == Message.Stage && !IsHost && !Playing && ReadStage(data, length, tag)) return;
		if (length == sizeof(int))
		{
			int value = BitConverter.ToInt32(data, HeaderSize);
			switch (type)
			{
			case Message.Heartbeat:
				return;
			case Message.Benchmark:
				ReceiveScore(link, tag, value);
				return;
			case Message.Probe when Playing && !IsHost && tag <= PlayerCount:
				guestPing = (value >> 16) - 1;
				hostWait = tag - 1;
				SendValue(0, Message.Echo, value);
				return;
			case Message.Echo when Playing && IsHost:
				latency?.Echo(link, value, now);
				return;
			case Message.Desync when Playing && IsHost && ZXCoop.IsCurrentCheckpoint(value):
				RequestSync(true);
				return;
			case Message.Resync when Playing && IsHost:
				if (now >= nextManual && ZXCoop.CanRecover)
				{
					nextManual = now + 10000;
					RequestSync(false, true);
				}
				return;
			case Message.PickColor when IsHost && (Staging || State == Phase.Starting):
				if (Resume != null) return; // Stale request predating the save selection.
				if ((uint)value >= Palette.Length) break;
				if (!Taken(link, value)) SetColor(link, value);
				PublishStage(link); // Even collisions need a reply to release the picker.
				return;
			case Message.Ready when IsHost && !Playing:
				if (value != _lobbyRevision || State == Phase.Starting) return;
				_ready |= 1 << link;
				RosterRevision++;
				if (_ready == GuestMask) State = Phase.Ready;
				SendControl(Message.ReadyMask, _ready);
				return;
			case Message.ReadyMask when !IsHost && Staging && (value & ~GuestMask) == 0:
				_ready |= value;
				RosterRevision++;
				return;
			case Message.Start when !IsHost && PickingColor && value == _lobbyRevision:
				return; // The pending color change cancels this start.
			case Message.Start when !IsHost && State == Phase.Ready && value == _lobbyRevision && _ready == GuestMask:
				if (!ZXCoopWorkshop.Verify(Setup, out string error)) { Fail(error); return; }
				State = Phase.Starting;
				_deadline = now + SetupTimeout;
				SendControl(Message.Ack, value);
				return;
			case Message.Ack when IsHost && !Playing:
				if (value != _lobbyRevision || State != Phase.Starting) return;
				_acks |= 1 << link;
				if (_acks == GuestMask && SendControl(Message.Commit, value)) State = Phase.Playing;
				return;
			case Message.Commit when !IsHost && State == Phase.Starting && value == _lobbyRevision:
				State = Phase.Playing;
				return;
			}
		}
		Fail("Unexpected multiplayer message. All players must use the same co-op version.");
	}

	internal static string TakeError()
	{
		string error = _error;
		_error = null;
		return error;
	}

	internal static void Leave()
	{
		Close(null);
	}

	internal static void Fail(string reason)
	{
		Close(reason);
	}

	private static void CloseLink(CSteamID id)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return;
#endif
		SteamNetworking.CloseP2PSessionWithUser(id);
	}

	private static void Close(string reason)
	{
		if (DXGame.Current != null && !DXGame.Current.IsDrawingThread)
		{
			DXGame.Current.InvokeOnStartFrame(() => Close(reason));
			return;
		}
		if (Playing) reason = ZXCoop.Disconnected(reason);
		State = Phase.Idle;
		_relay = null;
		ResetConnection();
 		if (reason != null)
 		{
 			// ZXCoop.Stop also leaves during the scene change; preserve the failure for the menu.
			DXLog.Write("Multiplayer: " + reason);
 			_error = reason;
 		}
		_disconnect = null;
		for (int i = IsHost ? 1 : 0; i < (IsHost ? PlayerCount : 1); i++)
			if (Players[i] != CSteamID.Nil) CloseLink(Players[i]);
		if (_lobby != CSteamID.Nil) SteamMatchmaking.LeaveLobby(_lobby);
		// Keep pending call results registered: Steam can still enter a cancelled lobby.
		_self = _lobby = _invitation = CSteamID.Nil;
		Array.Clear(Players, 0, Players.Length);
		Array.Clear(Names, 0, Names.Length);
		Array.Clear(Scores, 0, Scores.Length);
		LocalLink = 0;
		ResetSave();
		PlayerCount = 1;
		_ready = _acks = _lobbyRevision = 0;
		RosterRevision++;
		InvitedBy = null;
		JoinRequested = IsHost = false;
		Setup = null;
		FullPreview = false;
		Colors = DefaultColors;
		PickingColor = false;
	}
}
