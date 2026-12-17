using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using DXVision;
using ZX;
using ZX.Components;
using ZX.Entities;
using Part = CoopCheckpoint.Part;

// The input window is shorter than one proof interval: at most one sample can
// be in flight. Retain its values, not live actors (which may already be gone).
// No additional messages, strings or file writes on a healthy checkpoint.
internal sealed class ZXCoopDiagnostics
{
	private const int PageSize = 256, MaxPages = 8192;
	private const int KeepLogs = 10;
	private struct Actor
	{
		internal ulong Id, Template, Target;
		internal int Team, Health, Command;
		internal PointF Position, Destination;
		internal ushort Width, Height;
		internal byte Colony, Attacker;

		internal void Write(BinaryWriter writer)
		{
			writer.Write(Id); writer.Write(Template); writer.Write(Team); writer.Write(Colony);
			writer.Write(Width); writer.Write(Height);
			writer.Write(Position.X); writer.Write(Position.Y);
			writer.Write(Health); writer.Write(Attacker); writer.Write(Command);
			writer.Write(Target); writer.Write(Destination.X); writer.Write(Destination.Y);
		}

		internal static Actor Read(BinaryReader reader) => new Actor {
			Id = reader.ReadUInt64(), Template = reader.ReadUInt64(), Team = reader.ReadInt32(), Colony = reader.ReadByte(),
			Width = reader.ReadUInt16(), Height = reader.ReadUInt16(),
			Position = new PointF(reader.ReadSingle(), reader.ReadSingle()), Health = reader.ReadInt32(),
			Attacker = reader.ReadByte(), Command = reader.ReadInt32(), Target = reader.ReadUInt64(),
			Destination = new PointF(reader.ReadSingle(), reader.ReadSingle())
		};

		internal string Difference(in Actor other)
		{
			if (Id != other.Id) return "ID/order";
			if (Template != other.Template) return "Template";
			if (Team != other.Team) return "Team";
			if (Colony != other.Colony) return "Colony";
			if (Width != other.Width || Height != other.Height) return "Footprint";
			if (Position != other.Position) return "Position";
			if (Health != other.Health) return "Health";
			if (Attacker != other.Attacker) return "Last attacker";
			return Command != other.Command ? "Command" : null;
		}

		public override string ToString() => FormattableString.Invariant($"id={Id:X16} template={Template:X16} team={Team} colony={Colony} size={Width}x{Height} pos=({Position.X:R},{Position.Y:R}) hp={Health} lastHit={Attacker} command={Command} target={Target:X16} dest=({Destination.X:R},{Destination.Y:R})");
	}

	private sealed class Page
	{
		internal readonly Actor[] Rows = new Actor[PageSize];
		internal ulong Prefix;
	}

	private readonly List<Page> pages = new();
	private readonly int[] stock = new int[CoopRecovery.Resources * CoopSetup.MaxPlayers];
	private int turn = -1, count;
	private ulong noise;
	private static int PageCount(int n) => (n + PageSize - 1) / PageSize;
	internal string Summary => $"World turn {turn}, {count} actors; infected activity {noise:X16} (diagnostic only).";

	internal void Begin(int worldTurn, ZXLevelState level)
	{
		turn = worldTurn;
		count = 0;
		noise = 0;
		// Activity influences infected AI, not playback volume. Never turn a
		// difference in a diagnostic-only column into a recovery request.
		if (level.LayerActivity is int[,] activity)
			foreach (int cell in activity) noise = unchecked((noise ^ (uint)cell) * 1099511628211UL);
		for (int i = 0; i < ZXCoop.PlayerCount * CoopRecovery.Resources; i++)
			stock[i] = level.TradeStock((byte)(i / CoopRecovery.Resources), (ZXColonyLedger.Resource)(i % CoopRecovery.Resources));
	}

	internal void Add(CommandableEntity actor, PointF position, CLife life, CCommandable command, int order, CoopCheckpoint proof)
	{
		int index = count / PageSize;
		if (index == pages.Count) pages.Add(new Page());
		var page = pages[index];
		ref var row = ref page.Rows[count++ % PageSize];
		row.Id = actor.ID;
		row.Template = actor.Template.ID;
		row.Team = (int)actor.Team;
		row.Colony = actor.Colony;
		var size = actor is Structure ? actor.CellSize : Size.Empty;
		row.Width = (ushort)size.Width;
		row.Height = (ushort)size.Height;
		row.Position = position;
		row.Health = life?.Life ?? 0;
		row.Attacker = life?.LastAttackerColony ?? byte.MaxValue;
		row.Command = order;
		row.Target = command?.Target4.EntityRef3.IDEntity ?? 0;
		row.Destination = command?.Target4.Point11 ?? default;
		if (count % PageSize == 0) Seal(proof);
	}

	// Reuse the running proof, including the simulation's actual entity order.
	// The first differing prefix bounds the search without a second actor scan.
	internal void Seal(CoopCheckpoint proof)
	{
		if (count == 0) return;
		ulong hash = 0;
		for (var part = Part.Roster; part < Part.Count; part++)
			hash = unchecked((hash ^ proof[part]) * 1099511628211UL);
		pages[(count - 1) / PageSize].Prefix = hash;
	}

	// A drift freeze carries only block fingerprints ahead of the normal repair
	// proposal. Even 2 million actors fit under the existing reliable packet cap.
	internal byte[] WithOffer(byte[] repair)
	{
		if (turn < 0 || PageCount(count) > MaxPages) return null;
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(turn); writer.Write(count);
		for (int i = 0; i < PageCount(count); i++) writer.Write(pages[i].Prefix);
		if (repair != null) writer.Write(repair);
		return stream.ToArray();
	}

	private static int ReadCount(BinaryReader reader)
	{
		int n = reader.ReadInt32();
		if ((uint)n > PageSize * MaxPages) throw new InvalidDataException("Invalid diagnostic actor count.");
		return n;
	}

	internal byte[] Answer(byte[] data, ref int offset, ref int length)
	{
		using var stream = new MemoryStream(data, offset, length, false);
		using var reader = new BinaryReader(stream);
		int sample = reader.ReadInt32(), other = ReadCount(reader);
		int first = -1;
		for (int i = 0; i < PageCount(other); i++)
		{
			ulong hash = reader.ReadUInt64();
			if (first < 0 && (i >= PageCount(count) || hash != pages[i].Prefix)) first = i;
		}
		offset += (int)stream.Position;
		length -= (int)stream.Position;
		if (sample != turn || turn < 0 || PageCount(count) > MaxPages) return null;
		if (first < 0 && count != other) first = Math.Min(count, other) / PageSize;
		return Sample(first);
	}

	internal byte[] Sample(int page)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(turn); writer.Write(count); writer.Write(page); writer.Write(noise);
		foreach (int value in stock) writer.Write(value);
		if (page != -1)
			for (int i = 0; i < Math.Min(PageSize, count - page * PageSize); i++) pages[page].Rows[i].Write(writer);
		return stream.ToArray();
	}

	internal string Compare(byte[] data, int offset, int length, byte seat, out int page)
	{
		using var stream = new MemoryStream(data, offset, length, false);
		using var reader = new BinaryReader(stream);
		int sample = reader.ReadInt32(), other = ReadCount(reader);
		page = reader.ReadInt32();
		if (sample != turn || turn < 0 || page < -1 || page >= PageCount(Math.Max(count, other)) || page > PageCount(Math.Min(count, other)))
			throw new InvalidDataException("Unexpected diagnostic sample.");
		ulong activity = reader.ReadUInt64();
		var report = new StringBuilder($"World turn {turn}: colony {ZXColonies.Local} / {seat} (local / peer). Activity {noise:X16} / {activity:X16}.\n");
		for (int i = 0; i < stock.Length; i++)
		{
			int amount = reader.ReadInt32();
			if (amount != stock[i]) report.AppendLine($"Colony {i / CoopRecovery.Resources} {(ZXColonyLedger.Resource)(i % CoopRecovery.Resources)}: {stock[i]} / {amount}");
		}
		bool found = false;
		if (page >= 0)
		{
			int start = page * PageSize;
			for (int i = 0; i < PageSize && start + i < Math.Max(count, other); i++)
			{
				bool here = start + i < count, there = start + i < other;
				var remote = there ? Actor.Read(reader) : default;
				if (found) continue;
				var own = here ? pages[page].Rows[i] : default;
				string field = !here || !there ? "Missing actor" : own.Difference(remote);
				if (field == null) continue;
				report.AppendLine($"First differing actor [{start + i}]: {field}");
				report.AppendLine("Local: " + (here ? own.ToString() : "missing"));
				report.AppendLine("Peer:  " + (there ? remote.ToString() : "missing"));
				found = true;
			}
		}
		if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected diagnostic data.");
		if (!found) report.AppendLine("No differing actor in sample; see checkpoint and colony fields.");
		return report.ToString();
	}

	internal static void OpenLog()
	{
		try
		{
			var dir = Directory.CreateDirectory(Path.Combine(ZXGame.GetText542(), "Match Logs"));
			string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture);
			DXLog.MatchFile = Path.Combine(dir.FullName, $"Match-{stamp}-{Guid.NewGuid():N}.log");
			var files = dir.GetFiles("Match-????????-??????-???????-????????????????????????????????.log");
			Array.Sort(files, (a, b) => string.CompareOrdinal(b.Name, a.Name));
			for (int i = KeepLogs - 1; i < files.Length; i++)
			{
				var file = files[i];
				if (file.Name.Length != 66 || !Guid.TryParseExact(file.Name.Substring(30, 32), "N", out _)) continue;
				string actors = Path.ChangeExtension(file.FullName, ".actors.gz");
				if (File.Exists(actors)) File.Delete(actors);
				file.Delete();
			}
		}
		catch (Exception ex) when (CoopSave.FileError(ex)) { DXLog.Write("Match log setup: " + ex.Message); }
	}

	// An opening mismatch cannot enter the recovery handshake. Keep an ordered
	// local table so even that failure is diagnosable without a running peer.
	internal void SaveOpening()
	{
		if (DXLog.MatchFile == null) return;
		using var file = File.Create(Path.ChangeExtension(DXLog.MatchFile, ".actors.gz"));
		using var gzip = new GZipStream(file, CompressionLevel.Fastest);
		using var text = new StreamWriter(gzip);
		text.WriteLine(Summary);
		for (int i = 0; i < count; i++) text.WriteLine(pages[i / PageSize].Rows[i % PageSize].ToString());
	}
}
