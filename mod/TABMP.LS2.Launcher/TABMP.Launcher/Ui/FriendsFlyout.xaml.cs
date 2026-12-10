using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TABMP.Launcher.Steam;

namespace TABMP.Launcher.Ui;

/// <summary>A friend in the invite list.</summary>
public sealed class FriendVm : Notifier
{
	private ImageSource _avatar;

	private string _name;

	private string _statusText;

	private Brush _statusBrush;

	private bool _invited;

	public ulong Id { get; set; }

	public string Name
	{
		get => _name;
		set
		{
			Set(ref _name, value);
			Initial = Avatars.Initial(value);
		}
	}

	public string Initial { get; private set; }

	public ImageSource Avatar
	{
		get => _avatar;
		set => Set(ref _avatar, value);
	}

	public string StatusText
	{
		get => _statusText;
		set => Set(ref _statusText, value);
	}

	public Brush StatusBrush
	{
		get => _statusBrush;
		set => Set(ref _statusBrush, value);
	}

	public bool Invited
	{
		get => _invited;
		set
		{
			Set(ref _invited, value);
			Raise(nameof(InviteText), nameof(InviteGlyph), nameof(CanInvite));
		}
	}

	public string InviteText => _invited ? "Invited" : "Invite";

	public string InviteGlyph => _invited ? "\uE73E" : "\uE8FA";

	public bool CanInvite => !_invited;

	public static (string text, Brush brush) Describe(FriendStatus s)
	{
		return s switch
		{
			FriendStatus.InThisGame => ("Playing They Are Billions", Fx.Good),
			FriendStatus.Online => ("Online", Fx.Online),
			FriendStatus.Away => ("Away", Fx.Warn),
			_ => ("Offline", Fx.Offline)
		};
	}
}

/// <summary>The "Invite friends" flyout: a searchable list of Steam friends with their status and an Invite button.</summary>
internal partial class FriendsFlyout : UserControl
{
	private readonly ObservableCollection<FriendVm> _items = new ObservableCollection<FriendVm>();

	/// <summary>Friends invited while this window is open (they stay marked).</summary>
	private readonly HashSet<ulong> _invited = new HashSet<ulong>();

	/// <summary>Asks to invite a friend; returns false if the invite couldn't be sent.</summary>
	public Func<ulong, bool> InviteRequested;

	public event Action CloseRequested;

	public FriendsFlyout()
	{
		InitializeComponent();
		List.ItemsSource = _items;
	}

	/// <summary>Reloads the friend list from Steam (sorted by Steam: in this game, online / away, offline), filtered by the search.</summary>
	public void Refresh()
	{
		if (!SteamService.Available)
		{
			_items.Clear();
			Empty.Text = "Steam isn't available: " + SteamService.UnavailableReason;
			Empty.Visibility = Visibility.Visible;
			return;
		}
		string q = Search.Text.Trim();
		IReadOnlyList<SteamFriend> all = SteamService.Friends() ?? new List<SteamFriend>();
		List<SteamFriend> shown = all.Where(f => q.Length == 0 || (f.Name ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
		// Update in place where the order is unchanged (no flicker while statuses change), else rebuild.
		bool same = shown.Count == _items.Count && shown.Select(f => f.Id).SequenceEqual(_items.Select(v => v.Id));
		if (!same)
		{
			_items.Clear();
			foreach (SteamFriend f in shown)
			{
				_items.Add(new FriendVm { Id = f.Id });
			}
		}
		for (int i = 0; i < shown.Count; i++)
		{
			SteamFriend f = shown[i];
			FriendVm vm = _items[i];
			vm.Name = f.Name;
			(vm.StatusText, vm.StatusBrush) = FriendVm.Describe(f.Status);
			vm.Avatar = Avatars.Get(f.Id);
			vm.Invited = _invited.Contains(f.Id);
		}
		int playing = all.Count(f => f.Status == FriendStatus.InThisGame);
		int online = all.Count(f => f.Status != FriendStatus.Offline);
		Subtitle.Text = all.Count == 0 ? "Friends who own the game can join your party." : $"{online} online · {playing} playing They Are Billions";
		Empty.Text = all.Count == 0 ? "Your Steam friends list is empty." : "No friend matches \"" + q + "\".";
		Empty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
	}

	/// <summary>A friend's avatar arrived.</summary>
	public void AvatarArrived(ulong id)
	{
		FriendVm vm = _items.FirstOrDefault(x => x.Id == id);
		if (vm != null)
		{
			vm.Avatar = Avatars.Get(id);
		}
	}

	public void FocusSearch()
	{
		Search.Focus();
		Search.SelectAll();
	}

	/// <summary>The party was left: friends can be invited again.</summary>
	public void ResetInvites()
	{
		_invited.Clear();
		foreach (FriendVm vm in _items)
		{
			vm.Invited = false;
		}
	}

	private void Search_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

	private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

	private void Invite_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.Tag is FriendVm vm && InviteRequested != null && InviteRequested(vm.Id))
		{
			_invited.Add(vm.Id);
			vm.Invited = true;
		}
	}
}
