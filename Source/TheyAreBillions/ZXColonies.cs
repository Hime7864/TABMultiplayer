using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using ZX;
using ZX.Entities;

// Team still determines diplomacy. Colony determines control, economy and power.
// Never derive a simulation owner from a local selection, camera or Steam ID.
internal static class ZXColonies
{
    [ThreadStatic] private static byte? owner;
    internal static byte Local { get; set; }
    internal static byte Current => owner ?? (DXSimulationRandom.Active ? (byte)0 : Local);
    internal static bool Owns(ZXEntity entity) => !ZXCoop.Active || entity.Colony == Current;
    internal static bool LocalControl(ZXEntity entity) => !ZXCoop.Active || entity.Team != ZXTeamType.Player || entity.Colony == Local;

    // Presentation only. Current is the simulated actor, which can be remote
    // even on the host. Workers inherit the producer's colony but not its team.
    internal static bool CanHear(DXEntity source) =>
        !ZXCoop.Active || (!ZXCoop.Restoring && (source is not ZXEntity entity ||
            entity.Colony == Local || (entity.Team != ZXTeamType.Player && entity is not Colonist)));

    internal static bool Alive(byte colony) => ZXColonySurvival.Alive(colony);
    internal static byte? FirstAlive
    {
        get
        {
            for (byte seat = 0; seat < ZXCoop.PlayerCount; seat++)
                if (Alive(seat)) return seat;
            return null;
        }
    }
    internal static Color ColorFor(byte colony) => ZXParty.ColorFor(colony);
    internal static Scope Use(byte colony) => new Scope(colony);

    // DXGame's type index returns its live HashSet (also for an empty type).
    // Iterate it directly in simulation passes, without Cast<T> or boxing.
    internal static HashSet<DXEntity> Entities<T>() where T : ZXEntity =>
        (HashSet<DXEntity>)DXGame.Current.EntitiesOfType(typeof(T));

    internal readonly struct Scope : IDisposable
    {
        private readonly byte? before;
        internal Scope(byte colony) { before = owner; owner = colony; }
        public void Dispose() => owner = before;
    }
}
