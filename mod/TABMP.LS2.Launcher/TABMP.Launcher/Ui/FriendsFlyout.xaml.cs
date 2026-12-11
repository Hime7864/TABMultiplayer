using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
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
	/// <summary>How long a friend shows "Invited" after an invite before they can be invited again.</summary>
	internal const int InviteCooldownMs = 3000;

	private readonly ObservableCollection<FriendVm> _items = new ObservableCollection<FriendVm>();

	/// <summary>The friends invited in the last <see cref="InviteCooldownMs"/>, with when (<see cref="Environment.TickCount"/>).</summary>
	private readonly Dictionary<ulong, int> _invitedAt = new Dictionary<ulong, int>();

	/// <summary>Ends the cooldowns (runs while there are any).</summary>
	private readonly DispatcherTimer _cooldown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };

	/// <summary>Asks to invite a friend; returns false if the invite couldn't be sent.</summary>
	public Func<ulong, bool> InviteRequested;

	public event Action CloseRequested;

	public FriendsFlyout()
	{
		InitializeComponent();
		List.ItemsSource = _items;
		_cooldown.Tick += delegate
		{
			EndCooldowns();
		};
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
		IReadOnlyList<FriendParty> parties = SteamParty.FriendParties;
		for (int i = 0; i < shown.Count; i++)
		{
			SteamFriend f = shown[i];
			FriendVm vm = _items[i];
			vm.Name = f.Name;
			(vm.StatusText, vm.StatusBrush) = FriendVm.Describe(f.Status);
			FriendParty party = parties.FirstOrDefault(p => p.FriendId == f.Id);
			if (party != null)
			{
				vm.StatusText = "In a TABMP party" + (party.Members > 0 ? $" ({party.Members}/{party.Max})" : "");
				vm.StatusBrush = Fx.Good;
			}
			vm.Avatar = Avatars.Get(f.Id);
			vm.Invited = _invitedAt.ContainsKey(f.Id);
		}
		int playing = all.Count(f => f.Status == FriendStatus.InThisGame);
		int online = all.Count(f => f.Status != FriendStatus.Offline);
		Subtitle.Text = $"{online} online · {playing} playing They Are Billions";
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

	/// <summary>The friends whose invite is <see cref="InviteCooldownMs"/> old can be invited again (whether they declined, ignored or missed it).</summary>
	private void EndCooldowns()
	{
		int now = Environment.TickCount;
		foreach (ulong id in _invitedAt.Where(x => now - x.Value >= InviteCooldownMs).Select(x => x.Key).ToList())
		{
			_invitedAt.Remove(id);
			FriendVm vm = _items.FirstOrDefault(x => x.Id == id);
			if (vm != null)
			{
				vm.Invited = false;
			}
		}
		if (_invitedAt.Count == 0)
		{
			_cooldown.Stop();
		}
	}

	private void Search_TextChanged(object sender, TextChangedEventArgs e) => Refresh();

	private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

	private void Invite_Click(object sender, RoutedEventArgs e)
	{
		if ((sender as FrameworkElement)?.Tag is FriendVm vm && !vm.Invited && InviteRequested != null && InviteRequested(vm.Id))
		{
			_invitedAt[vm.Id] = Environment.TickCount;
			vm.Invited = true;
			_cooldown.Start();
		}
	}
}
