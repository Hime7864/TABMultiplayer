using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using DXVision;
using Steamworks;
using ZX;
using static Steamworks.EItemState;

// Only a published ID, the SHA-256 of CustomLevel.TABLevel and a display name
// cross the wire. Never interpret a peer's strings as paths, URLs or file data.
internal static partial class ZXCoopWorkshop
{
	private const EItemState Pending = k_EItemStateDownloading | k_EItemStateDownloadPending;
	private const EItemState Available = k_EItemStateSubscribed | k_EItemStateInstalled;
	private const string Mismatch = "Map version differs. Update in Steam or reselect the map.";

#if COLONY_CHECK
	private static ulong checkId;
	private static string checkFile;

	internal static CoopSetup StageLocal(string fileName, ulong id, int seed)
	{
		if (!ZXCoop.CheckRequested || id == 0 || !Path.IsPathRooted(fileName))
			throw new InvalidOperationException("A local Workshop check needs a file and published ID.");
		checkId = id;
		checkFile = fileName;
		return Stage(id, 1, seed);
	}
#endif

	private static EItemState State(ulong id)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested) return id == checkId ? Available : k_EItemStateNone;
#endif
		return (EItemState)SteamUGC.GetItemState(new PublishedFileId_t(id));
	}

	private static bool Installed(EItemState state) => (state & (Available | Pending | k_EItemStateNeedsUpdate)) == Available;

	private static string FileName(ulong id)
	{
#if COLONY_CHECK
		if (ZXCoop.CheckRequested && checkId == id) return checkFile;
#endif
		if (!Installed(State(id)) || !SteamUGC.GetItemInstallInfo(new PublishedFileId_t(id), out _, out var folder, 1024, out _) ||
			!Path.IsPathRooted(folder))
			throw new InvalidDataException("Install the selected Workshop map in Steam first.");
		return Path.Combine(folder, "CustomLevel.TABLevel");
	}

	private static FileStream OpenMap(ulong id)
	{
		string file = FileName(id);
		if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
			throw new InvalidDataException("Workshop level must be a regular file.");
		return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
	}

	private static string Hash(FileStream file)
	{
		using var sha = SHA256.Create();
		return Convert.ToBase64String(sha.ComputeHash(file));
	}

	internal static bool Verify(CoopSetup setup, out string error)
	{
		error = null;
		if (!setup.IsWorkshop) return true;
		try
		{
			using var file = OpenMap(setup.WorkshopId);
			if (Hash(file) == setup.WorkshopDigest) return true;
			error = Mismatch;
		}
		catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is InvalidOperationException)
		{
			error = ex is InvalidDataException ? ex.Message : "Cannot read the installed Workshop map. Check Steam.";
		}
		return false;
	}

	internal static string Title(ZXFileInfo info)
	{
		var name = info.Title?.Trim();
		if (name?.StartsWith("@", StringComparison.Ordinal) == true)
			name = info.GetText491(ZXGame.LanguageType)?.Trim();
		if (string.IsNullOrEmpty(name)) return "Workshop " + info.SteamID;
		int bytes = 0, end = 0;
		while (end < name.Length)
		{
			char c = name[end];
			int size = char.IsSurrogatePair(name, end) ? 2 : 1;
			if (char.IsControl(c) || size == 1 && char.IsSurrogate(c)) break;
			bytes += size == 2 ? 4 : c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
			if (bytes > CoopSetup.TitleBytes) break;
			end += size;
		}
		return end == 0 ? "Workshop " + info.SteamID : name.Substring(0, end);
	}

	internal static CoopSetup Stage(ulong id, int revision, int seed)
	{
		using var file = OpenMap(id);
		var info = ZXFileInfo.GetFileInfo(file.Name) ?? throw new InvalidDataException("Invalid Workshop level.");
		info.PreviewImage?.Dispose();
		info.FileName = file.Name;
		info.SteamID = id;
		var theme = info.MapThemeType == ZXMapThemeType.None ? ZXMapThemeType.BR : info.MapThemeType;
		return new CoopSetup(revision, seed, theme, workshopId: id, workshopDigest: Hash(file), workshopTitle: Title(info));
	}

	// Owned by the menu, never by a received packet. An explicit user action
	// starts a subscription; Steam is responsible for all content delivery.
	internal sealed class Install : IDisposable
	{
		internal readonly ulong Id;
		internal bool AvailableLocally { get; private set; }
		internal string Message { get; private set; }
		internal string Action { get; private set; }
		private readonly PublishedFileId_t item;
		private CallResult<SteamUGCRequestUGCDetailsResult_t> details;
		private CallResult<RemoteStorageSubscribePublishedFileResult_t> subscription;
		private long nextPoll, deadline;
		private DateTime modified;
		private string error;

		internal Install(ulong id)
		{
			Id = id;
			item = new PublishedFileId_t(id);
			Poll();
		}

		internal void Request()
		{
			if (Action == null) return;
			error = null;
			nextPoll = 0;
			deadline = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
			if ((State(Id) & k_EItemStateSubscribed) != 0) { Download(); return; }
			details ??= CallResult<SteamUGCRequestUGCDetailsResult_t>.Create(DetailsReceived);
			var call = SteamUGC.RequestUGCDetails(item, 0);
			if (call == SteamAPICall_t.Invalid) Fail("Steam could not find this Workshop item.");
			else details.Set(call);
		}

		private void DetailsReceived(SteamUGCRequestUGCDetailsResult_t result, bool failed)
		{
			var data = result.m_details;
			if (failed || data.m_eResult != EResult.k_EResultOK || data.m_bBanned || data.m_nPublishedFileId.m_PublishedFileId != Id ||
				data.m_nConsumerAppID.m_AppId != 644930 || data.m_eFileType != EWorkshopFileType.k_EWorkshopFileTypeFirst)
			{
				Fail("Not an available They Are Billions Workshop map.");
				return;
			}
			subscription ??= CallResult<RemoteStorageSubscribePublishedFileResult_t>.Create(Subscribed);
			var call = SteamUGC.SubscribeItem(item);
			if (call == SteamAPICall_t.Invalid) Fail("Steam could not subscribe to this map.");
			else subscription.Set(call);
		}

		private void Subscribed(RemoteStorageSubscribePublishedFileResult_t result, bool failed)
		{
			if (failed || result.m_eResult != EResult.k_EResultOK || result.m_nPublishedFileId.m_PublishedFileId != Id)
				Fail("Steam could not subscribe to this map.");
			else Download();
		}

		private void Download()
		{
			nextPoll = 0;
			var state = State(Id);
			if ((state & Pending) == 0 && !SteamUGC.DownloadItem(item, true))
				Fail("Steam could not download this map.");
		}

		private void Fail(string reason)
		{
			deadline = nextPoll = 0;
			error = reason;
		}

		// Poll UGC at most twice a second. File changes invalidate a rendered
		// preview, but timestamps are never used in place of a digest check.
		internal bool Poll()
		{
			long now = Stopwatch.GetTimestamp();
			if (now < nextPoll) return false;
			nextPoll = now + Stopwatch.Frequency / 2;
			bool available = AvailableLocally;
			var previous = modified;
			string message = Message, action = Action;
			var state = State(Id);
			AvailableLocally = Installed(state);
			Action = null;
			if (AvailableLocally)
			{
				try
				{
					string file = FileName(Id);
					AvailableLocally = File.Exists(file);
					if (AvailableLocally) modified = File.GetLastWriteTimeUtc(file);
				}
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
				{
					AvailableLocally = false;
				}
			}
			if (AvailableLocally)
			{
				deadline = 0;
				error = Message = null;
			}
			else if ((state & Pending) != 0)
			{
				deadline = now + 30 * Stopwatch.Frequency;
				Message = SteamUGC.GetItemDownloadInfo(item, out var done, out var total) && total > 0
					? $"Downloading Workshop map… {done * 100 / total}%" : "Waiting for Steam to install this map…";
			}
			else if (now < deadline) Message = "Requesting Workshop map from Steam…";
			else
			{
				if (deadline != 0)
				{
					details?.Cancel();
					subscription?.Cancel();
					Fail("Steam request timed out. Check your connection.");
				}
				bool subscribed = (state & k_EItemStateSubscribed) != 0;
				Action = subscribed ? "Download" : "Subscribe";
				Message = error ?? (subscribed ? "Download this map through Steam to play." : "Subscribe on Steam to install this map.");
			}
			return available != AvailableLocally || previous != modified || message != Message || action != Action;
		}

		public void Dispose()
		{
			details?.Dispose();
			subscription?.Dispose();
		}
	}
}
