using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace TABMP;

[Serializable]
public sealed class Config
{
	public static Config Current;

	public string Engine = "rebuilt";

	public Mode Mode;

	public string Recording = "";

	public string Instance = "";

	public bool Verbose;

	public bool Fields;

	public bool FieldsPlayer;

	public bool FieldsActive;

	public long DetailFrom = -1L;

	public long DetailTo = -1L;

	public int TicksPerFrame = 1;

	public bool QuickStart;

	public bool HarmonyEngine;

	public int FieldsEvery = 1;

	public int FramesPerTick = 1;

	public bool Lean;

	public int Players = 2;

	public bool Diagnostics = true;

	public string PlayerName = "";

	public bool ShowMoveMarkers = true;

	public bool ShowBuildMarkers = true;

	public bool ShowPings = true;

	public bool PingSound = true;

	public bool ShowGhosts = true;

	public bool ShowInfo = true;

	public bool SeamlessReload = true;

	public bool SaveFilter = true;

	public string Password = "";

	public bool Upnp;

	public string HostGame = "";

	public string NewGameName = "";

	public string NewSeed = "";

	public string HostSave = "";

	public int NewTheme = 1;

	public float NewDuration = 1f;

	public float NewPopulation = 1f;

	public int PingSeconds = 5;

	public bool OrderMarkers = true;

	public bool AutoResync = true;

	public bool EndTest;

	public bool Profile;

	public bool FastPaths = true;

	public bool Watch;

	public bool DrawTrace;

	public bool SerializeTicks;

	public string Reference = "";

	public bool NoStop;

	public bool LiveInput;

	public long MaxTicks;

	public int AutoRuns = 3;

	public bool TwoProcess;

	public string Continue = "";

	public int Preload;

	public string UpdateOrder = "";

	public bool OrderFree;

	public int Parallel;

	public int TileCells;

	public int TileColours;

	public bool MultiCore;

	public bool Smooth = true;

	public bool EvenPhysics = true;

	public bool InstantFeedback = true;

	public bool AutoDelay = true;

	public string MenuHost = "";

	public string MenuJoin = "";

	public bool MenuLive = true;

	public bool ClearPools = true;

	public bool ClearPoolsForced;

	public int ChecksumInterval = 1;

	public int TestDesync = -1;

	/// <summary>0.11.2: after a resync the game resumes by itself 3 s after both players are in.</summary>
	public bool ResyncResume = true;

	/// <summary>0.11.2: the start state's entity capture uses several cores (--serial-capture = one, as before).</summary>
	public bool ParallelCapture = true;

	/// <summary>0.12.0: a desync is repaired in place (only the differing units are sent); the full resync if that fails.</summary>
	public bool Repair = true;

	/// <summary>0.12.4: the physics rebuild makes new bodies for the ones it can't read (they froze in the old space).</summary>
	public bool BodyFix = true;

	/// <summary>0.13.0: a new map's 6 s intro is skipped when the game is hosted or recorded (--no-intro-skip).</summary>
	public bool SkipIntro = true;

	/// <summary>0.13.6: a repair also sends the moving units within 3 tiles of each unit that differs (--no-repair-neighbours).</summary>
	public bool RepairNeighbours = true;

	public string Window = "";

	public string WindowPos = "";

	public int Port = 27077;

	public string JoinAddress = "127.0.0.1";

	public int Monitor = -1;

	public double CameraJitter;

	public bool CameraFollow = true;

	public long Affinity;

	public bool Fast = true;

	public bool QuitAtEnd = true;

	public bool GridFix = true;

	public bool TickStats = true;

	public bool TickStatsForced;

	public bool BetweenFlush = true;

	public bool BetweenFlushForced;

	public bool ResultDialog = true;

	public int InputDelay = 2;

	public string ModDir = "";

	public static int AutoThreads => Math.Max(1, Math.Min(4, Environment.ProcessorCount - 2));

	public bool InDetailWindow(long t)
	{
		if ((DetailFrom < 0 || t >= DetailFrom) && (DetailTo < 0 || t <= DetailTo))
		{
			if (FieldsEvery > 1)
			{
				return t % FieldsEvery == 0;
			}
			return true;
		}
		return false;
	}

	public static string DefaultPath(string modDir)
	{
		return Path.Combine(modDir, "TABMP.ini");
	}

	public static string NormEngine(string v)
	{
		v = (v ?? "").Trim().ToLowerInvariant();
		switch (v)
		{
		default:
			return "rebuilt";
		case "woven":
		case "weave":
		case "weaved":
			return "woven";
		case "original":
		case "orig":
		case "embedded":
			return "original";
		}
	}

	public static Config Load(string path)
	{
		Config config = new Config();
		if (!File.Exists(path))
		{
			return config;
		}
		string[] array = File.ReadAllLines(path);
		for (int i = 0; i < array.Length; i++)
		{
			string text = array[i].Trim();
			if (text.Length != 0 && !text.StartsWith(";") && !text.StartsWith("#") && !text.StartsWith("["))
			{
				int num = text.IndexOf('=');
				if (num > 0)
				{
					config.Set(text.Substring(0, num).Trim().ToLowerInvariant(), text.Substring(num + 1).Trim());
				}
			}
		}
		return config;
	}

	public void Save(string path)
	{
		File.WriteAllText(path, "; TABMP (engine rebuild project) settings\r\n; engine = rebuilt | woven | original\r\nengine=" + Engine + "\r\n");
	}

	private void Set(string k, string v)
	{
		// 0.11.2 (added after the source was rebuilt from the binaries; the switch below is the compiler's)
		if (k == "resyncresume") { ResyncResume = v != "0"; return; }
		if (k == "parallelcapture") { ParallelCapture = v != "0"; return; }
		if (k == "repair") { Repair = v != "0"; return; }
		if (k == "bodyfix") { BodyFix = v != "0"; return; }
		if (k == "skipintro") { SkipIntro = v != "0"; return; }
		if (k == "repairneighbours") { RepairNeighbours = v != "0"; return; }
		if (k == null)
		{
			return;
		}
		switch (k.Length)
		{
		case 6:
			switch (k[0])
			{
			case 'e':
				if (k == "engine")
				{
					Engine = NormEngine(v);
				}
				break;
			case 'w':
				if (k == "window")
				{
					Window = v;
				}
				break;
			case 'f':
				if (k == "fields")
				{
					Fields = v == "1";
				}
				break;
			case 'n':
				if (k == "nostop")
				{
					NoStop = v == "1";
				}
				break;
			case 's':
				if (k == "smooth")
				{
					Smooth = v != "0";
				}
				break;
			case 'm':
				if (k == "moddir")
				{
					ModDir = v;
				}
				break;
			}
			break;
		case 4:
			switch (k[0])
			{
			case 'm':
				if (k == "mode")
				{
					Mode = (Mode)Enum.Parse(typeof(Mode), v, ignoreCase: true);
				}
				break;
			case 'f':
				if (k == "fast")
				{
					Fast = v != "0";
				}
				break;
			case 'l':
				if (k == "lean")
				{
					Lean = v == "1";
				}
				break;
			case 'p':
				if (k == "port")
				{
					int.TryParse(v, out Port);
				}
				break;
			case 'j':
				if (k == "join")
				{
					JoinAddress = v;
				}
				break;
			case 'u':
				if (k == "upnp")
				{
					Upnp = v == "1";
				}
				break;
			}
			break;
		case 9:
			switch (k[0])
			{
			case 'r':
				if (!(k == "recording"))
				{
					if (k == "reference")
					{
						Reference = v;
					}
				}
				else
				{
					Recording = v;
				}
				break;
			case 'q':
				if (k == "quitatend")
				{
					QuitAtEnd = v != "0";
				}
				break;
			case 't':
				if (!(k == "tickstats"))
				{
					if (k == "tilecells")
					{
						int.TryParse(v, out TileCells);
					}
				}
				else
				{
					TickStats = v != "0";
				}
				break;
			case 'd':
				if (k == "drawtrace")
				{
					DrawTrace = v == "1";
				}
				break;
			case 'w':
				if (k == "windowpos")
				{
					WindowPos = v;
				}
				break;
			case 's':
				if (k == "showpings")
				{
					ShowPings = v != "0";
				}
				break;
			case 'p':
				if (k == "pingsound")
				{
					PingSound = v != "0";
				}
				break;
			case 'f':
				if (k == "fastpaths")
				{
					FastPaths = v == "1";
				}
				break;
			case 'l':
				if (k == "liveinput")
				{
					LiveInput = v == "1";
				}
				break;
			case 'o':
				if (k == "orderfree")
				{
					OrderFree = v == "1";
				}
				break;
			case 'm':
				if (k == "multicore")
				{
					MultiCore = v == "1";
				}
				break;
			case 'a':
				if (k == "autodelay")
				{
					AutoDelay = v != "0";
				}
				break;
			case 'b':
			case 'c':
			case 'e':
			case 'g':
			case 'h':
			case 'i':
			case 'j':
			case 'k':
			case 'n':
			case 'u':
			case 'v':
				break;
			}
			break;
		case 8:
			switch (k[6])
			{
			case 'c':
				if (k == "instance")
				{
					Instance = v;
				}
				break;
			case 't':
				if (!(k == "affinity"))
				{
					if (k == "detailto")
					{
						long.TryParse(v, out DetailTo);
					}
				}
				else
				{
					long.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out Affinity);
				}
				break;
			case 'f':
				if (k == "showinfo")
				{
					ShowInfo = v != "0";
				}
				break;
			case 'r':
				if (k == "password")
				{
					Password = v;
				}
				break;
			case 'm':
				if (!(k == "hostgame"))
				{
					if (k == "newtheme")
					{
						int.TryParse(v, out NewTheme);
					}
				}
				else
				{
					HostGame = v;
				}
				break;
			case 'v':
				if (!(k == "hostsave"))
				{
					if (k == "menulive")
					{
						MenuLive = v != "0";
					}
				}
				else
				{
					HostSave = v;
				}
				break;
			case 'u':
				if (k == "continue")
				{
					Continue = v;
				}
				break;
			case 'k':
				if (k == "maxticks")
				{
					long.TryParse(v, out MaxTicks);
				}
				break;
			case 'e':
				if (k == "parallel")
				{
					int.TryParse(v, out Parallel);
				}
				break;
			case 's':
				if (k == "menuhost")
				{
					MenuHost = v;
				}
				break;
			case 'i':
				if (k == "menujoin")
				{
					MenuJoin = v;
				}
				break;
			case 'd':
			case 'g':
			case 'h':
			case 'j':
			case 'l':
			case 'n':
			case 'o':
			case 'p':
			case 'q':
				break;
			}
			break;
		case 7:
			switch (k[2])
			{
			case 'r':
				if (k == "verbose")
				{
					Verbose = v == "1" || v.ToLowerInvariant() == "true";
				}
				break;
			case 'n':
				if (k == "monitor")
				{
					int.TryParse(v, out Monitor);
				}
				break;
			case 'i':
				if (k == "gridfix")
				{
					GridFix = v != "0";
				}
				break;
			case 'o':
				if (k == "profile")
				{
					Profile = v == "1";
				}
				break;
			case 'd':
				if (k == "endtest")
				{
					EndTest = v == "1";
				}
				break;
			case 'a':
				if (k == "players")
				{
					int.TryParse(v, out Players);
				}
				break;
			case 'w':
				if (k == "newseed")
				{
					NewSeed = v;
				}
				break;
			case 'e':
				if (k == "preload")
				{
					int.TryParse(v, out Preload);
				}
				break;
			}
			break;
		case 12:
			switch (k[6])
			{
			case 'j':
				if (k == "camerajitter")
				{
					double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out CameraJitter);
				}
				break;
			case 'd':
				if (k == "resultdialog")
				{
					ResultDialog = v != "0";
				}
				break;
			case 'n':
				if (k == "betweenflush")
				{
					BetweenFlush = v != "0";
				}
				break;
			case 'p':
				if (k == "fieldsplayer")
				{
					FieldsPlayer = v == "1";
				}
				break;
			case 'a':
				if (!(k == "fieldsactive"))
				{
					if (k == "ordermarkers")
					{
						OrderMarkers = v != "0";
					}
				}
				else
				{
					FieldsActive = v == "1";
				}
				break;
			case 'f':
				if (k == "camerafollow")
				{
					CameraFollow = v != "0";
				}
				break;
			}
			break;
		case 15:
			switch (k[0])
			{
			case 't':
				if (k == "tickstatsforced")
				{
					TickStatsForced = v == "1";
				}
				break;
			case 's':
				if (k == "showmovemarkers")
				{
					ShowMoveMarkers = v != "0";
				}
				break;
			case 'i':
				if (k == "instantfeedback")
				{
					InstantFeedback = v != "0";
				}
				break;
			}
			break;
		case 10:
			switch (k[3])
			{
			case 'a':
				if (!(k == "detailfrom"))
				{
					if (k == "clearpools")
					{
						ClearPools = v == "1";
					}
				}
				else
				{
					long.TryParse(v, out DetailFrom);
				}
				break;
			case 'c':
				if (k == "quickstart")
				{
					QuickStart = v == "1";
				}
				break;
			case 'o':
				if (k == "autoresync")
				{
					AutoResync = v != "0";
				}
				break;
			case 'y':
				if (k == "playername")
				{
					PlayerName = v;
				}
				break;
			case 'w':
				if (k == "showghosts")
				{
					ShowGhosts = v != "0";
				}
				break;
			case 't':
				if (k == "testdesync")
				{
					int.TryParse(v, out TestDesync);
				}
				break;
			case 'e':
				if (k == "savefilter")
				{
					SaveFilter = v != "0";
				}
				break;
			case 'p':
				if (k == "twoprocess")
				{
					TwoProcess = v == "1";
				}
				break;
			case 'u':
				if (k == "inputdelay")
				{
					int.TryParse(v, out InputDelay);
				}
				break;
			}
			break;
		case 13:
			switch (k[0])
			{
			case 't':
				if (k == "ticksperframe")
				{
					int.TryParse(v, out TicksPerFrame);
				}
				break;
			case 'h':
				if (k == "harmonyengine")
				{
					HarmonyEngine = v == "1";
				}
				break;
			case 'n':
				if (k == "newpopulation")
				{
					float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out NewPopulation);
				}
				break;
			case 'f':
				if (k == "framespertick")
				{
					int.TryParse(v, out FramesPerTick);
				}
				break;
			}
			break;
		case 11:
			switch (k[4])
			{
			case 'd':
				if (k == "fieldsevery")
				{
					int.TryParse(v, out FieldsEvery);
				}
				break;
			case 'n':
				if (k == "diagnostics")
				{
					Diagnostics = v != "0";
				}
				break;
			case 'a':
				if (k == "newgamename")
				{
					NewGameName = v;
				}
				break;
			case 'u':
				if (k == "newduration")
				{
					float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out NewDuration);
				}
				break;
			case 's':
				if (k == "pingseconds")
				{
					int.TryParse(v, out PingSeconds);
				}
				break;
			case 't':
				if (k == "updateorder")
				{
					UpdateOrder = v ?? "";
				}
				break;
			case 'p':
				if (k == "evenphysics")
				{
					EvenPhysics = v != "0";
				}
				break;
			case 'c':
				if (k == "tilecolours")
				{
					int.TryParse(v, out TileColours);
				}
				break;
			}
			break;
		case 14:
			switch (k[2])
			{
			case 'r':
				if (k == "serializeticks")
				{
					SerializeTicks = v == "1";
				}
				break;
			case 'a':
				if (k == "seamlessreload")
				{
					SeamlessReload = v != "0";
				}
				break;
			}
			break;
		case 16:
			switch (k[0])
			{
			case 's':
				if (k == "showbuildmarkers")
				{
					ShowBuildMarkers = v != "0";
				}
				break;
			case 'c':
				if (k == "clearpoolsforced")
				{
					ClearPoolsForced = v == "1";
				}
				break;
			}
			break;
		case 18:
			if (k == "betweenflushforced")
			{
				BetweenFlushForced = v == "1";
			}
			break;
		case 5:
			if (k == "watch")
			{
				Watch = v == "1";
			}
			break;
		case 17:
			break;
		}
	}

	public string Serialize()
	{
		StringBuilder sb = new StringBuilder();
		A("engine", Engine);
		A("mode", Mode);
		A("recording", Recording);
		A("instance", Instance);
		A("verbose", Verbose ? 1 : 0);
		A("window", Window);
		A("monitor", Monitor);
		A("camerajitter", CameraJitter);
		A("affinity", Affinity.ToString("X"));
		A("fast", Fast ? 1 : 0);
		A("quitatend", QuitAtEnd ? 1 : 0);
		A("resultdialog", ResultDialog ? 1 : 0);
		A("gridfix", GridFix ? 1 : 0);
		A("tickstats", TickStats ? 1 : 0);
		A("tickstatsforced", TickStatsForced ? 1 : 0);
		A("betweenflush", BetweenFlush ? 1 : 0);
		A("betweenflushforced", BetweenFlushForced ? 1 : 0);
		A("fields", Fields ? 1 : 0);
		A("fieldsplayer", FieldsPlayer ? 1 : 0);
		A("fieldsactive", FieldsActive ? 1 : 0);
		A("detailfrom", DetailFrom);
		A("detailto", DetailTo);
		A("ticksperframe", TicksPerFrame);
		A("quickstart", QuickStart ? 1 : 0);
		A("harmonyengine", HarmonyEngine ? 1 : 0);
		A("fieldsevery", FieldsEvery);
		A("lean", Lean ? 1 : 0);
		A("serializeticks", SerializeTicks ? 1 : 0);
		A("drawtrace", DrawTrace ? 1 : 0);
		A("windowpos", WindowPos);
		A("port", Port);
		A("join", JoinAddress);
		A("watch", Watch ? 1 : 0);
		A("profile", Profile ? 1 : 0);
		A("endtest", EndTest ? 1 : 0);
		A("autoresync", AutoResync ? 1 : 0);
		A("ordermarkers", OrderMarkers ? 1 : 0);
		A("players", Players);
		A("diagnostics", Diagnostics ? 1 : 0);
		A("playername", PlayerName);
		A("showmovemarkers", ShowMoveMarkers ? 1 : 0);
		A("showbuildmarkers", ShowBuildMarkers ? 1 : 0);
		A("showghosts", ShowGhosts ? 1 : 0);
		A("testdesync", TestDesync);
		A("resyncresume", ResyncResume ? 1 : 0);
		A("parallelcapture", ParallelCapture ? 1 : 0);
		A("repair", Repair ? 1 : 0);
		A("bodyfix", BodyFix ? 1 : 0);
		A("skipintro", SkipIntro ? 1 : 0);
		A("repairneighbours", RepairNeighbours ? 1 : 0);
		A("showpings", ShowPings ? 1 : 0);
		A("showinfo", ShowInfo ? 1 : 0);
		A("seamlessreload", SeamlessReload ? 1 : 0);
		A("savefilter", SaveFilter ? 1 : 0);
		A("password", Password);
		A("upnp", Upnp ? 1 : 0);
		A("hostgame", HostGame);
		A("newgamename", NewGameName);
		A("newseed", NewSeed);
		A("hostsave", HostSave);
		A("newtheme", NewTheme);
		A("newduration", NewDuration.ToString(CultureInfo.InvariantCulture));
		A("newpopulation", NewPopulation.ToString(CultureInfo.InvariantCulture));
		A("pingsound", PingSound ? 1 : 0);
		A("pingseconds", PingSeconds);
		A("fastpaths", FastPaths ? 1 : 0);
		A("reference", Reference);
		A("twoprocess", TwoProcess ? 1 : 0);
		A("continue", Continue);
		A("nostop", NoStop ? 1 : 0);
		A("liveinput", LiveInput ? 1 : 0);
		A("maxticks", MaxTicks);
		A("framespertick", FramesPerTick);
		A("preload", Preload);
		A("updateorder", UpdateOrder);
		A("orderfree", OrderFree ? 1 : 0);
		A("parallel", Parallel);
		A("multicore", MultiCore ? 1 : 0);
		A("smooth", Smooth ? 1 : 0);
		A("evenphysics", EvenPhysics ? 1 : 0);
		A("instantfeedback", InstantFeedback ? 1 : 0);
		A("autodelay", AutoDelay ? 1 : 0);
		A("menuhost", MenuHost);
		A("menujoin", MenuJoin);
		A("menulive", MenuLive ? 1 : 0);
		A("tilecells", TileCells);
		A("tilecolours", TileColours);
		A("clearpools", ClearPools ? 1 : 0);
		A("clearpoolsforced", ClearPoolsForced ? 1 : 0);
		A("camerafollow", CameraFollow ? 1 : 0);
		A("inputdelay", InputDelay);
		A("moddir", ModDir);
		return sb.ToString();
		void A(string k, object v)
		{
			sb.Append(k).Append('=').Append(Convert.ToString(v, CultureInfo.InvariantCulture))
				.Append('\n');
		}
	}

	public static Config Deserialize(string s)
	{
		Config config = new Config();
		string[] array = s.Split('\n');
		foreach (string text in array)
		{
			int num = text.IndexOf('=');
			if (num > 0)
			{
				config.Set(text.Substring(0, num), text.Substring(num + 1).Trim());
			}
		}
		return config;
	}

	public string Describe()
	{
		StringBuilder stringBuilder = new StringBuilder(Mode.ToString().ToLowerInvariant() + " " + Engine);
		if (CameraJitter > 0.0)
		{
			stringBuilder.Append(" camjitter=").Append(CameraJitter.ToString(CultureInfo.InvariantCulture)).Append("s");
		}
		if (Affinity != 0L)
		{
			stringBuilder.Append(" affinity=0x").Append(Affinity.ToString("X"));
		}
		if (!string.IsNullOrEmpty(Window))
		{
			stringBuilder.Append(" window=").Append(Window);
		}
		if (Verbose)
		{
			stringBuilder.Append((!Fields) ? " verbose" : (FieldsActive ? " verbose+activefields" : (FieldsPlayer ? " verbose+playerfields" : " verbose+fields")));
		}
		if (Verbose && (DetailFrom >= 0 || DetailTo >= 0))
		{
			stringBuilder.Append($" window={DetailFrom}..{DetailTo}");
		}
		if (Verbose && FieldsEvery > 1)
		{
			stringBuilder.Append($" every={FieldsEvery}");
		}
		if (TicksPerFrame > 1)
		{
			stringBuilder.Append($" tpf={TicksPerFrame}");
		}
		if (FramesPerTick > 1)
		{
			stringBuilder.Append($" fpt={FramesPerTick}");
		}
		if (Preload > 0)
		{
			stringBuilder.Append($" preload={Preload}");
		}
		if (!string.IsNullOrEmpty(UpdateOrder))
		{
			stringBuilder.Append(" order=" + UpdateOrder);
		}
		if (OrderFree)
		{
			stringBuilder.Append(" orderfree");
		}
		if (Parallel > 1)
		{
			stringBuilder.Append($" parallel={Parallel}");
		}
		if (!Smooth)
		{
			stringBuilder.Append(" nosmooth");
		}
		if (TileCells > 0 || TileColours > 0)
		{
			stringBuilder.Append($" tiles={((TileCells > 0) ? TileCells : 16)}x{((TileColours > 0) ? TileColours : 3)}");
		}
		if (SerializeTicks)
		{
			stringBuilder.Append(" serialized");
		}
		if (DrawTrace)
		{
			stringBuilder.Append(" drawtrace");
		}
		if (Watch)
		{
			stringBuilder.Append(" watch");
		}
		if (Profile)
		{
			stringBuilder.Append(" profile");
		}
		if (EndTest)
		{
			stringBuilder.Append(" end-test");
		}
		if (!FastPaths)
		{
			stringBuilder.Append(" no-fast-paths");
		}
		if (LiveInput)
		{
			stringBuilder.Append(" liveinput");
		}
		if (Mode == Mode.Record && TwoProcess)
		{
			stringBuilder.Append(" twoprocess");
		}
		if (Mode == Mode.Host)
		{
			stringBuilder.Append($" port={Port}");
		}
		if (Mode == Mode.Join)
		{
			stringBuilder.Append($" to={JoinAddress}:{Port}");
		}
		if (MaxTicks > 0)
		{
			stringBuilder.Append($" max={MaxTicks}");
		}
		if (ClearPoolsForced)
		{
			stringBuilder.Append(ClearPools ? " clearpools" : " keeppools");
		}
		if (QuickStart && (Mode == Mode.Record || Mode == Mode.Host))
		{
			stringBuilder.Append(" quickstart");
		}
		if (HarmonyEngine)
		{
			stringBuilder.Append(" harmony-engine");
		}
		if (Mode == Mode.Replay && !GridFix)
		{
			stringBuilder.Append(" nogridfix");
		}
		if (!TickStats)
		{
			stringBuilder.Append(" framestats");
		}
		if (!BetweenFlush)
		{
			stringBuilder.Append(" nobetweenflush");
		}
		if (Mode == Mode.Replay && !CameraFollow && CameraJitter <= 0.0)
		{
			stringBuilder.Append(" camerabase");
		}
		return stringBuilder.ToString();
	}
}
