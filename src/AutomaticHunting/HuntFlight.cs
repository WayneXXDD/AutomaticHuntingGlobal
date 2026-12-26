#nullable enable
using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace AutomaticHunting;

internal enum HuntGoal { MapFlag, WorldPosition, Landing, Hover }

internal interface IHuntMapping
{
    bool Available { get; }
    bool Ready { get; }
    bool CanFly { get; }
    bool Busy { get; }
    bool OwnsRoute { get; }
    MeshStatus Mesh();
    Vector3? Floor(Vector3 point, float radius);
    Task Move(Vector3 point, bool fly);
    Task Stop();
}

// All state transitions run on the framework thread. Move's task represents the
// whole flight, including pathfinding. It must never block the hunt scanner.
internal sealed class HuntFlight(IHuntMapping api)
{
    private Task? movement;
    private Task? draining;
    private CancellationToken owner;
    private uint territory;

    internal static NavigationPreference Select(NavigationPreference preference, bool mtr, bool vnav) =>
        preference switch
        {
            NavigationPreference.Auto => mtr || !vnav ? NavigationPreference.MappingTheRealm : NavigationPreference.Vnavmesh,
            _ => preference
        };

    internal bool Pending => movement is { IsCompleted: false } || Draining;
    internal bool Draining => draining is { IsCompleted: false };

    internal void Unloaded()
    {
        // An unloaded provider may leave tasks without a result. Their
        // exceptions are still observed, but they cannot own a new session.
        movement = null;
        draining = null;
        owner = default;
        territory = 0;
    }
    internal bool NeedsStop(uint current) => movement is { IsCompleted: false } &&
        (owner.IsCancellationRequested || current != territory);

    internal bool Ready(uint target, uint current, bool fly = true)
    {
        if (target == 0 || target != current || !api.Available || !api.Ready) return false;
        var mesh = api.Mesh();
        return mesh.TerritoryId == target && mesh.GroundReady && (!fly || mesh.FlightReady);
    }

    internal static bool AtHeight(bool mtr, Vector3 player, Vector3 point) =>
        !mtr || MathF.Abs(player.Y - point.Y) <= 3f;

    private static bool Valid(Vector3 point) =>
        float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z);

    private Vector3? Resolve(Vector3 point, HuntGoal goal)
    {
        if (!Valid(point)) return null;
        if (goal == HuntGoal.Hover || goal == HuntGoal.WorldPosition) return point;
        // Flags have no reliable Y. A known monster location must not snap
        // to the roof or floor of another level on a multi-level map.
        bool flag = goal == HuntGoal.MapFlag;
        float radius = flag ? 5f : 2.5f;
        var origin = point with { Y = flag ? 1024f : point.Y + 3f };
        var floor = api.Floor(origin, radius);
        if (floor is { } f && Valid(f) && (flag || MathF.Abs(f.Y - point.Y) <= 3f) &&
            (f.X - point.X) * (f.X - point.X) + (f.Z - point.Z) * (f.Z - point.Z) <= radius * radius)
            return f;
        return flag ? null : point;
    }

    internal bool Begin(uint target, uint current, bool mounted, Vector3 point, HuntGoal goal,
        CancellationToken token, bool fly = true)
    {
        token.ThrowIfCancellationRequested();
        if (Pending || (fly && !mounted) || !Ready(target, current, fly) || (fly && !api.CanFly) || api.Busy) return false;
        if (Resolve(point, goal) is not { } destination) return false;
        token.ThrowIfCancellationRequested();
        Task job = api.Move(destination, fly);
        Observe(job);
        owner = token;
        territory = target;
        movement = job;
        draining = null;
        Check(token);
        return true;
    }

    internal void Check(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (token != owner || movement == null) return;
        if (movement.Exception is { } error) throw new InvalidOperationException("MTR 尋路失敗", error.GetBaseException());
        if (movement.IsCanceled) throw new InvalidOperationException("MTR 路線已中斷");
    }

    internal Task Stop(CancellationToken? expected = null)
    {
        if (expected.HasValue && expected.Value != owner) return Task.CompletedTask;
        if (draining is { IsCompleted: false }) return draining;
        if (movement is not { IsCompleted: false } job)
        {
            movement = null;
            return Task.CompletedTask;
        }
        // StopAsync is caller-scoped. Also guard ownership because MTR can
        // have a different caller's route by the time a worker is cancelled.
        Task stop = api.Available && api.OwnsRoute ? api.Stop() : Task.CompletedTask;
        draining = Task.WhenAll(stop, Observe(job));
        Observe(draining);
        movement = null;
        return draining;
    }

    private static Task Observe(Task task) =>
        task.ContinueWith(static t => { _ = t.Exception; }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
