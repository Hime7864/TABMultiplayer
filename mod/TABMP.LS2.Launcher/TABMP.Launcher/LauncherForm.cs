using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace TABMP.Launcher;

/// <summary>
/// The first launcher window (engine smoke test: choose the engine and play / record / replay). Superseded by
/// <see cref="MainForm"/> and no longer opened; kept for reference.
/// </summary>
internal sealed class LauncherForm : Form
{
	private readonly RadioButton _rebuilt = new RadioButton
	{
		Text = "Rebuilt engine  (DXVision compiled from the decompiled source)",
		AutoSize = true
	};

	private readonly RadioButton _original = new RadioButton
	{
		Text = "Original engine  (the one inside TheyAreBillions.exe)",
		AutoSize = true
	};

	private readonly RadioButton _mSmoke = new RadioButton
	{
		Text = "Play (no harness)",
		AutoSize = true
	};

	private readonly RadioButton _mRecord = new RadioButton
	{
		Text = "Record",
		AutoSize = true
	};

	private readonly RadioButton _mReplay = new RadioButton
	{
		Text = "Replay the latest recording",
		AutoSize = true
	};

	/// <summary>Builds the window from <paramref name="cfg"/>; Launch writes the choices back into it.</summary>
	public LauncherForm(Config cfg, string modDir, string gameDir)
	{
		LauncherForm launcherForm = this;
		Text = "They Are Billions Multiplayer";
		base.FormBorderStyle = FormBorderStyle.FixedDialog;
		base.MaximizeBox = false;
		base.MinimizeBox = false;
		base.StartPosition = FormStartPosition.CenterScreen;
		base.AutoScaleMode = AutoScaleMode.Dpi;
		base.ClientSize = new Size(500, 370);
		Font = new Font("Segoe UI", 9.5f);
		base.Controls.Add(new Label
		{
			Text = "Engine smoke test",
			Font = new Font("Segoe UI", 15f, FontStyle.Bold),
			AutoSize = true,
			Location = new Point(18, 14)
		});
		base.Controls.Add(new Label
		{
			Text = ("TABMP " + TABMP.ModInfo.Version + " - single player only, no multiplayer yet"),
			AutoSize = true,
			ForeColor = Color.DimGray,
			Location = new Point(20, 46)
		});
		GroupBox groupBox = new GroupBox
		{
			Text = "Mode",
			Location = new Point(18, 244),
			Size = new Size(464, 56)
		};
		_mSmoke.Location = new Point(12, 24);
		_mRecord.Location = new Point(150, 24);
		_mReplay.Location = new Point(240, 24);
		groupBox.Controls.Add(_mSmoke);
		groupBox.Controls.Add(_mRecord);
		groupBox.Controls.Add(_mReplay);
		base.Controls.Add(groupBox);
		_mSmoke.Checked = cfg.Mode == Mode.Off;
		_mRecord.Checked = cfg.Mode == Mode.Record;
		_mReplay.Checked = cfg.Mode == Mode.Replay;
		GroupBox groupBox2 = new GroupBox
		{
			Text = "Engine",
			Location = new Point(18, 74),
			Size = new Size(464, 84)
		};
		_rebuilt.Location = new Point(12, 24);
		_original.Location = new Point(12, 50);
		groupBox2.Controls.Add(_rebuilt);
		groupBox2.Controls.Add(_original);
		base.Controls.Add(groupBox2);
		string path = Path.Combine(modDir, "DXVision.Rebuilt.dll");
		string text2;
		if (File.Exists(path))
		{
			string text;
			using (MD5 mD = MD5.Create())
			{
				text = string.Concat(from x in mD.ComputeHash(File.ReadAllBytes(path))
					select x.ToString("x2"));
			}
			text2 = "DXVision.Rebuilt.dll found (md5 " + text.Substring(0, 12) + "...).";
		}
		else
		{
			text2 = "DXVision.Rebuilt.dll is MISSING from this folder - the rebuilt option would fall back to the original.";
			_rebuilt.Enabled = false;
			cfg.Engine = "original";
		}
		base.Controls.Add(new Label
		{
			Text = text2 + "\r\nGame folder: " + gameDir + "\r\nLogs go to this folder; recordings and replays to runs\\.",
			Location = new Point(20, 168),
			Size = new Size(462, 70),
			ForeColor = Color.DimGray
		});
		Button button = new Button
		{
			Text = "Launch",
			Width = 110,
			Height = 32,
			Location = new Point(372, 322),
			DialogResult = DialogResult.OK
		};
		Button button2 = new Button
		{
			Text = "Cancel",
			Width = 90,
			Height = 32,
			Location = new Point(274, 322),
			DialogResult = DialogResult.Cancel
		};
		base.Controls.Add(button);
		base.Controls.Add(button2);
		base.AcceptButton = button;
		base.CancelButton = button2;
		_rebuilt.Checked = cfg.Engine == "rebuilt";
		_original.Checked = cfg.Engine != "rebuilt";
		button.Click += delegate
		{
			cfg.Engine = (launcherForm._rebuilt.Checked ? "rebuilt" : "original");
			cfg.Mode = (launcherForm._mRecord.Checked ? Mode.Record : (launcherForm._mReplay.Checked ? Mode.Replay : Mode.Off));
			if (cfg.Mode == Mode.Replay && string.IsNullOrEmpty(cfg.Recording))
			{
				cfg.Recording = "latest";
			}
		};
	}
}
