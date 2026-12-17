using System;
using System.IO;
using DXVision;
using Steamworks;

internal static partial class ZXParty
{
	// Every recovery opens a fresh epoch on the same private lobby. Players[]
	// remains the frozen, authenticated link order, even when a member leaves.
	// A seat number in a packet never grants access to a vacated colony.
	private enum Recovery { None, Requesting, Comparing, Transferring }
	private const string ReservedKey = "tab-return";
	private const int RejoinMs = 180000;
	private static Recovery recovery;
	private static int epoch, absent, lostLinks, replies, needsWorld, lastRebuild = -1000;
	private static bool unlocked, repairingDrift, lastVote;
	private static long retryAt, recoveryUntil, lastInvite, nextManual;
	private static byte[] offer, comparison;
	private static int comparedLinks;
	private static CoopSave syncWorld;
	internal static bool Recovering => recovery != Recovery.None;
	internal static bool ReplayingDrift { get; private set; }
	internal static bool LinkInterrupted => lostLinks != 0;
	internal static string RecoveryStatus { get; private set; } = string.Empty;

	private static void ClearRecovery()
	{
		recovery = Recovery.None;
		RecoveryStatus = string.Empty;
		offer = comparison = null;
		comparedLinks = 0;
		syncWorld = null;
		absent = lostLinks = replies = needsWorld = 0;
		retryAt = recoveryUntil = 0;
		unlocked = repairingDrift = lastVote = false;
	}

	private static void ResetConnection()
	{
		ClearRecovery();
		epoch = 0;
		lastRebuild = -1000;
		lastInvite = nextManual = 0;
		ReplayingDrift = false;
		ResetTelemetry();
	}

	private static bool SetReturnAccess(bool open)
	{
		if (unlocked == open) return true;
#if COLONY_CHECK
		if (!ZXCoop.CheckRequested)
#endif
		{
			string reserved = open ? "," + string.Join(",", SteamRoster()) + "," : string.Empty;
			if (!SteamMatchmaking.SetLobbyData(_lobby, ReservedKey, reserved))
			{
				Fail("Could not reserve the original Steam seats.");
				return false;
			}
		}
		if (!Joinable(open)) return false;
		unlocked = open;
		return true;
	}

	private static void InviteMissing(long now)
	{
		if (!IsHost || absent == 0 || now < lastInvite) return;
		lastInvite = now + 5000;
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return;
#endif
		for (int i = 1; i < PlayerCount; i++)
			if ((absent & (1 << i)) != 0) SteamMatchmaking.InviteUserToLobby(_lobby, Players[i]);
	}

	internal static bool RecoveryKey(DXKeys key)
	{
		if (!Playing || PlayerCount < 2) return false;
		if (key == DXKeys.F11 && IsHost && absent != 0)
		{
			InviteMissing(Clock.ElapsedMilliseconds);
			return true;
		}
		if (key != DXKeys.R || !DXInputState.Current.IsKeyPressed(DXKeys.Control) ||
			!DXInputState.Current.IsKeyPressed(DXKeys.Shift)) return false;
		long now = Clock.ElapsedMilliseconds;
		if (ZXCoop.CanRecover && !Recovering && now >= nextManual)
		{
			nextManual = now + 10000;
			RequestSync(false, true);
		}
		return true;
	}

	internal static void RequestSync(bool drift, bool full = false)
	{
		if (Recovering || !Playing) return;
		if (!ZXCoop.CanRecover)
		{
			Fail("No common starting state. Check the map and co-op version on every PC.");
			return;
		}
		if (IsHost) BeginFreeze(drift, full);
		else
		{
			ZXCoop.SuspendMatch(false);
			recovery = Recovery.Requesting;
			recoveryUntil = Clock.ElapsedMilliseconds + RejoinMs;
			RecoveryStatus = "Waiting for the host to synchronize…";
			requestReason = drift ? Message.Desync : full ? Message.Resync : Message.Hello;
			retryAt = 0;
		}
	}
	private static Message requestReason;

	private static void BeginFreeze(bool drift, bool full)
	{
		if (!ZXCoop.CanRecover)
		{
			Fail("A player disconnected before the match finished loading.");
			return;
		}
		int since = ZXCoop.WorldTurn - lastRebuild;
		if (drift && since < 180)
		{
			Fail("The restored simulation diverged again. Keep CoopDesync.txt from each player.");
			return;
		}
		ZXCoop.SuspendMatch(absent != 0 || lostLinks != 0);
		if (!Recovering) recoveryUntil = Clock.ElapsedMilliseconds + RejoinMs;
		epoch++;
		_relay = null;
		recovery = Recovery.Comparing;
		repairingDrift |= drift;
		offer = full ? null : ZXCoop.RepairOffer();
		comparison = drift && absent == 0 ? ZXCoop.Diagnostics?.WithOffer(offer) : null;
		comparedLinks = needsWorld = replies = 0;
		retryAt = transferOffset = 0;
		syncWorld = null;
		DXLog.Write($"Multiplayer: freeze {epoch}, turn {ZXCoop.WorldTurn}, missing mask {absent}, drift {repairingDrift}.");
	}

	private static void CheckReturningMembers(int count, long now)
	{
		int missing = 0;
		for (int i = 1; i < PlayerCount; i++)
			if (Array.IndexOf(Members, Players[i], 0, count) < 0) missing |= 1 << i;
		if (missing == absent) return;
		int left = missing & ~absent;
		absent = missing;
		if (left != 0)
		{
			for (int i = 1; i < PlayerCount; i++)
				if ((left & (1 << i)) != 0) CloseLink(Players[i]);
			BeginFreeze(false, true);
			if (!Playing || !SetReturnAccess(true)) return;
			InviteMissing(now);
		}
		retryAt = 0;
	}

	private static void Interrupted(long now)
	{
		// A reliable session can fail while Steam still lists both members.
		// Re-open only the failed transport, not the roster or its ownership.
		int lost = lostLinks;
		for (int i = 0; i < PlayerCount; i++) if ((lost & (1 << i)) != 0) CloseLink(Players[i]);
		if (IsHost)
		{
			if (!Recovering || recovery == Recovery.Transferring) BeginFreeze(false, true);
			else
			{
				ZXCoop.SuspendMatch(true);
				replies &= ~lost;
				retryAt = now + 1000;
			}
		}
		else if (!Recovering) RequestSync(false);
		else
		{
			recovery = Recovery.Requesting;
			requestReason = Message.Hello;
			retryAt = now + 1000;
		}
		lostLinks = 0;
	}

	private static void PumpRecovery(long now)
	{
		if (!Recovering) return;
		if (now >= recoveryUntil)
		{
			Fail("Timed out waiting for the original Steam party. Re-form the party to load the host’s recovery save.");
			return;
		}
		if (now < retryAt) return;
		retryAt = now + 1000;
		if (recovery == Recovery.Requesting)
		{
			SendValue(0, requestReason, requestReason == Message.Desync ? ZXCoop.ConflictTurn : 0);
			return;
		}
		if (!IsHost) return;
		if (recovery == Recovery.Transferring)
		{
			RecoveryStatus = "Sending verified game history… " + (100L * transferOffset / syncWorld.Data.Length) + "%";
			return;
		}
		int seconds = (int)((recoveryUntil - now + 999) / 1000);
		int missing = 1;
		while (missing < PlayerCount && ((1 << missing) & (absent | (GuestMask & ~replies))) == 0) missing++;
		RecoveryStatus = missing >= PlayerCount ? "Checking colony states…" :
			$"Waiting for {Names[missing]} · {(absent != 0 ? "F11 to invite · " : "")}{seconds}s";
		for (byte link = 1; link < PlayerCount; ++link)
		{
			if (((absent | replies) & (1 << link)) != 0) continue;
			if (comparison != null) SendOne(link, Message.Hold, comparison, 2);
			else if (offer != null) SendOne(link, Message.Hold, offer, 1);
			else SendValue(link, Message.Hold, 0);
		}
	}

	private static void SendHistory()
	{
		if (!ZXCoopWorkshop.Verify(Setup, out string error)) { Fail(error); return; }
		// A seed, the exact map digest and all sealed orders reconstruct the whole
		// world, including physics and scheduled work. Never load network-supplied
		// CLR objects, native handles or scripts from a host's game directory.
		syncWorld = ZXCoop.WorldForRecovery();
		recovery = Recovery.Transferring;
		recoveryUntil = Clock.ElapsedMilliseconds + RejoinMs;
		transferOffset = replies = 0;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(syncWorld.Data.Length);
		foreach (ulong id in SteamRoster()) writer.Write(id);
		SendPacket(Message.History, stream.ToArray(), 0);
	}

	private static void ExpectHistory(byte[] data, int length)
	{
		int count = (length - sizeof(int)) / sizeof(ulong);
		if (count < 2 || count > CoopSetup.MaxPlayers || length != sizeof(int) + count * sizeof(ulong))
			throw new InvalidDataException("Incorrect recovery roster.");
		int bytes = BitConverter.ToInt32(data, HeaderSize);
		if (bytes <= 0 || bytes > CoopSave.MaxBytes) throw new InvalidDataException("Invalid recovery length.");
		var ids = new ulong[count];
		for (int i = 0; i < count; ++i)
		{
			ids[i] = BitConverter.ToUInt64(data, HeaderSize + 4 + i * 8);
			var user = new CSteamID(ids[i]);
			if (!user.IsValid() || !user.BIndividualAccount() || (Playing && Players[i] != user))
				throw new InvalidDataException("A recovery seat changed accounts.");
		}
		int link = Array.IndexOf(ids, _self.m_SteamID);
		if (link <= 0 || ids[0] != Players[0].m_SteamID || CoopSeats.Match(ids, ids) == null || (Playing && count != PlayerCount))
			throw new InvalidDataException("This Steam account has no seat in the game.");
		long now = Clock.ElapsedMilliseconds;
		PlayerCount = count;
		LocalLink = (byte)link;
		for (int i = 1; i < count; ++i) SetMember(i, new CSteamID(ids[i]), now);
		recovery = Recovery.Transferring;
		recoveryUntil = now + RejoinMs;
		transferOffset = 0;
		incomingSave = new byte[bytes];
		RecoveryStatus = "Receiving the host’s game history…";
		RosterRevision++;
	}

	private static void AcceptHistory(CoopSave save)
	{
		if (Playing)
		{
			if (!Setup.SameMap(save.Header.Setup) || Colors != save.Header.Colors)
				throw new InvalidDataException("Map or colors changed during recovery.");
			for (byte link = 0; link < PlayerCount; link++)
				if (save.Seats.Colony(link) != Seats.Colony(link)) throw new InvalidDataException("Colony ownership changed.");
		}
		if (!ZXCoopWorkshop.Verify(save.Header.Setup, out string error)) throw new InvalidDataException(error);
		syncWorld = save;
		RecoveryStatus = "History verified. Waiting for all colonies…";
		SendValue(0, Message.Stored, 0);
	}

	private static void FinishRecovery(int mode)
	{
		if (mode != 0)
		{
			Resume = syncWorld;
			Setup = Resume.Header.Setup;
			Colors = Resume.Header.Colors;
			ReplayingDrift = mode == 2;
			if (ReplayingDrift) lastRebuild = Resume.Header.Turns;
		}
		_relay = null;
		long now = Clock.ElapsedMilliseconds;
		for (int i = 0; i < PlayerCount; i++) LastReceived[i] = now;
		State = Phase.Playing;
		ClearRecovery();
		ResetTelemetry();
		ZXCoop.ResumeVerifiedWorld(mode != 0);
	}

	private static void CommitRecovery()
	{
		int mode = syncWorld == null ? 0 : repairingDrift ? 2 : 1;
		if (SendPacket(Message.Resume, null, mode)) FinishRecovery(mode);
		else Fail("Steam could not confirm the restored match.");
	}

	private static void ReceiveRecovery(Message type, int stamp, byte link, byte[] data, int length)
	{
		byte tag = data[9];
		int value = length == 4 ? BitConverter.ToInt32(data, HeaderSize) : -1;
		try
		{
			if (type == Message.Hold && !IsHost && link == 0 && (Playing || State == Phase.Connecting) && stamp > 0)
			{
				if (stamp < epoch || stamp == epoch && !Recovering) return;
				if (stamp > epoch || recovery == Recovery.Requesting)
				{
					if (stamp > epoch) epoch = stamp;
					ZXCoop.SuspendMatch(false);
					incomingSave = null;
					syncWorld = null;
					recovery = Recovery.Comparing;
					recoveryUntil = Clock.ElapsedMilliseconds + RejoinMs;
					RecoveryStatus = "Paused · Synchronizing with the host…";
					RosterRevision++;
					int offset = HeaderSize;
					comparedLinks = 0;
					if (tag == 2 && Playing && ZXCoop.Diagnostics != null)
					{
						// Reliable order: the offending block arrives before Held,
						// and its response reaches this client before Resume.
						byte[] page = ZXCoop.Diagnostics.Answer(data, ref offset, ref length);
						if (page != null) SendOne(0, Message.ActorSample, page, 0);
						else comparedLinks = 1;
					}
					else comparedLinks = 1;
					lastVote = Playing && (tag == 1 || tag == 2 && length != 0) &&
						ZXCoop.RepairInPlace(CoopRecovery.Read(data, offset, length, PlayerCount));
				}
				if (recovery == Recovery.Comparing) SendValue(0, Message.Held, lastVote ? 1 : 0);
				return;
			}
			if (stamp != epoch || !Recovering) return;
			if (type == Message.ActorSample)
			{
				if (recovery != Recovery.Comparing || ZXCoop.Diagnostics == null || (comparedLinks & (1 << link)) != 0 ||
					(IsHost ? comparison == null || link == 0 || (absent & (1 << link)) != 0 : link != 0)) return;
				comparedLinks |= 1 << link;
				string detail = ZXCoop.Diagnostics.Compare(data, HeaderSize, length, Seats.Colony(link), out int page);
				ZXCoop.LogDifference(detail);
				if (IsHost) SendOne(link, Message.ActorSample, ZXCoop.Diagnostics.Sample(page), 0);
				return;
			}
			if (IsHost && type == Message.Held && value is 0 or 1)
			{
				if (recovery != Recovery.Comparing || (absent & (1 << link)) != 0) return;
				replies |= 1 << link;
				if (value == 0) needsWorld |= 1 << link;
				if (replies != GuestMask || absent != 0) return;
				if (!SetReturnAccess(false)) return;
				if (needsWorld != 0 || offer == null) SendHistory();
				else CommitRecovery();
				return;
			}
			if (!IsHost && type == Message.History && recovery == Recovery.Comparing)
			{
				ExpectHistory(data, length);
				return;
			}
			if (IsHost && type == Message.Stored && value == 0 && recovery == Recovery.Transferring && transferOffset == syncWorld.Data.Length)
			{
				replies |= 1 << link;
				if (replies == GuestMask) CommitRecovery();
				return;
			}
			if (!IsHost && type == Message.Resume && (value == 0 && recovery == Recovery.Comparing && lastVote ||
				value is 1 or 2 && recovery == Recovery.Transferring && syncWorld != null))
			{
				FinishRecovery(value);
				return;
			}
			throw new InvalidDataException("Unexpected recovery message.");
		}
		catch (Exception ex) when (CoopSave.FileError(ex)) { Fail("Could not synchronize: " + ex.Message); }
	}
}
