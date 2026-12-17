using System;
using System.Linq;
using DXVision;
using DXVision.GUI;
using ZX.GUI;

internal sealed partial class ZXSystem_StartScreen
{
	private DXObject[] _titleLayers;
	private ZXPartyMenu _partyMenu;
	private DXTextRenderer _linkRenderer;
	private static bool _launchParty = Environment.GetCommandLineArgs().Contains("-coop");

	private ZXButtonLink Link(string text, Action<DXButton> action, DXKeys key = DXKeys.None)
	{
		var link = new ZXButtonLink(text, key) { TextRenderer = _linkRenderer };
		link.Activated += sender =>
		{
			if (_flag10 && _partyMenu == null && !ZXGame.GetInstance().Flag15 && !DXModalScreen.IsInModal)
				action(sender);
		};
		return link;
	}

	private ZXButtonLink MultiplayerLink() => Link("Multiplayer", _ => OpenParty(), DXKeys.P);

	private void OpenParty()
	{
		_launchParty = false;
		if (_partyMenu != null) return;
		_partyMenu = new ZXPartyMenu(() =>
		{
			_partyMenu = null;
			ShowTitle(true);
		});
		ShowTitle(false);
	}

	private void ShowTitle(bool visible)
	{
		// The party modal shares the scene root. Skip only the native title layers.
		foreach (var layer in _titleLayers)
			layer.DefaultValueForSkipRenderingInNextFrame = layer.SkipRenderingInNextFrame = !visible;
		Scene.OnPostProcessing = visible ? ApplyTitleLighting : null;
	}

	private void UpdateParty()
	{
		if (!_flag10 || ZXGame.GetInstance().Flag15) return;
#if COLONY_CHECK
		if (_titleFrames > 0) return;
		if (ZXCoop.CheckRequested)
		{
			ZXCoop.CheckLobby(_partyMenu);
			if (_partyMenu == null) OpenParty();
		}
#endif
		if (_partyMenu != null)
		{
			if (ZXParty.Playing && _partyMenu.PreviewIdle)
			{
				_flag10 = false;
				_partyMenu.Close();
				ZXCoop.Start(ZXParty.Setup);
			}
			else _partyMenu.Update();
			return;
		}
		if (DXModalScreen.IsInModal) return;
		if (_launchParty || ZXParty.JoinRequested) OpenParty();
		else
		{
			string error = ZXParty.TakeError();
			if (error != null) ZXWindowManager.GetWindow8("Multiplayer", error, null);
		}
	}

#if COLONY_CHECK
	private int _titleFrames = Environment.GetEnvironmentVariable("TAB_CHECK_TITLE") == "1" ? 10 : 0;

	public override void OnFinishFrame()
	{
		base.OnFinishFrame();
		if (_titleFrames > 0 && _flag10 && _menu.Animation.Finished && !ZXGame.GetInstance().Flag15 && --_titleFrames == 0)
		{
			using var image = DXGame.Current.CaptureScreen();
			image.Save(System.IO.Path.Combine(ZXGame.GetText542(), "Startup.png"), System.Drawing.Imaging.ImageFormat.Png);
		}
	}
#endif
}
