using System.Numerics;

namespace AutomaticHunting;

internal enum FlagDecision { Invalid, Repeat, Nearby, Protected, Correction, New }

// Only accepted leader reports advance this clock. Manual flags and S marks have separate state.
internal sealed class LeaderFlagFilter
{
    private uint territory, map;
    private Vector2 point;
    private long acceptedAt;

    internal void Clear() => territory = 0;

    internal FlagDecision Observe(uint zone, uint mapId, Vector3 position, long nowMs, bool fightingA)
    {
        var next = new Vector2(position.X, position.Z);
        if (zone == 0 || !float.IsFinite(next.X) || !float.IsFinite(next.Y))
            return FlagDecision.Invalid;
        var decision = FlagDecision.New;
        if (zone == territory && mapId == map)
        {
            var distanceSquared = Vector2.DistanceSquared(point, next);
            bool recent = nowMs - acceptedAt is >= 0 and < 60_000;
            if (recent && distanceSquared < 25)
                return next == point ? FlagDecision.Repeat : FlagDecision.Nearby;
            if (distanceSquared < 2500)
            {
                if (fightingA) return FlagDecision.Protected;
                if (recent) decision = FlagDecision.Correction;
            }
        }
        territory = zone;
        map = mapId;
        point = next;
        acceptedAt = nowMs;
        return decision;
    }
}
