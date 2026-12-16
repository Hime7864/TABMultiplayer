using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using Steamworks;

// One Steam image per seat even when the portrait appears on multiple panels.
internal sealed class ZXColonyPortraits : IDisposable
{
    private readonly ZXCoopSkin ui;
    private readonly CSteamID[] ids = new CSteamID[CoopSetup.MaxPlayers];
    private readonly DXImage[] pictures = new DXImage[CoopSetup.MaxPlayers];
    private readonly List<(byte Seat, DXObject Face, DXObject Rim)> slots = new List<(byte, DXObject, DXObject)>();
    private readonly Callback<PersonaStateChange_t> changed;

    internal ZXColonyPortraits(ZXCoopSkin skin)
    {
        ui = skin;
        changed = Callback<PersonaStateChange_t>.Create(PersonaChanged);
    }

    internal static Color TextColor(byte seat)
    {
        var c = ZXParty.ColorFor(seat);
        return Color.FromArgb((3*c.R+255)/4, (3*c.G+255)/4, (3*c.B+255)/4);
    }

    internal static string Name(byte seat) => ZXParty.PlayerName(seat) ??
        (seat == ZXParty.LocalSeat ? ZXSteam.GetText767() : null) ?? "Player " + (seat + 1);

    internal DXObject Add(DXObject parent, byte seat, float x, float y, float size)
    {
        var frame = ui.Picture(parent, "Rim", x, y, size, size);
        var face = ui.Box(frame, size/16, size/16, size*7/8, size*7/8);
        var rim = ui.Picture(frame, "Ring", 0, 0, size, size);
        slots.Add((seat, face, rim));
        return frame;
    }

    internal void Refresh()
    {
        for (byte seat = 0; seat < ids.Length; seat++)
        {
            var id = ZXParty.PlayerId(seat);
            if (id == CSteamID.Nil && seat == ZXParty.LocalSeat) id = SteamUser.GetSteamID();
            if (ids[seat] != id) SetImage(seat, id);
        }
        foreach (var slot in slots)
        {
            slot.Face.Image = pictures[slot.Seat] ?? ZXCoopSkin.Art("Portrait" + slot.Seat);
            slot.Rim.ColorHue = ZXParty.ColorFor(slot.Seat);
        }
    }

    private void PersonaChanged(PersonaStateChange_t update)
    {
        if ((update.m_nChangeFlags & EPersonaChange.k_EPersonaChangeAvatar) == 0) return;
        for (byte seat = 0; seat < ids.Length; seat++)
        {
            if (ids[seat].m_SteamID != update.m_ulSteamID) continue;
            SetImage(seat, ids[seat]);
            Refresh();
            break;
        }
    }

    private void SetImage(byte seat, CSteamID id)
    {
        ids[seat] = id;
        pictures[seat]?.Dispose();
        var bitmap = ZXPartyArt.Portrait(id);
        pictures[seat] = bitmap == null ? null : new DXImageBitmap(bitmap);
    }

    public void Dispose()
    {
        changed.Dispose();
        foreach (var image in pictures) image?.Dispose();
    }
}
