#nullable enable
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace AutomaticHunting;

// Native MTR 2 calls. No dependency on its optional vnavmesh bridge.
internal sealed class HuntMappingIpc(IDalamudPluginInterface plugin) : IHuntMapping
{
    private const string Prefix = "MappingTheRealm.";
    private readonly ICallGateSubscriber<MeshStatus> mesh = plugin.GetIpcSubscriber<MeshStatus>(Prefix + "GetMeshStatus");
    private readonly ICallGateSubscriber<bool> ready = plugin.GetIpcSubscriber<bool>(Prefix + "IsReady");
    private readonly ICallGateSubscriber<bool> fly = plugin.GetIpcSubscriber<bool>(Prefix + "CanFly");
    private readonly ICallGateSubscriber<bool> owned = plugin.GetIpcSubscriber<bool>(Prefix + "IsPathingForCaller");
    private readonly ICallGateSubscriber<bool> pathing = plugin.GetIpcSubscriber<bool>(Prefix + "IsPathing");
    private readonly ICallGateSubscriber<bool> moving = plugin.GetIpcSubscriber<bool>(Prefix + "IsMoving");
    private readonly ICallGateSubscriber<Vector3, bool, float, Vector3?> floor =
        plugin.GetIpcSubscriber<Vector3, bool, float, Vector3?>(Prefix + "GetFloor");
    private readonly ICallGateSubscriber<Vector3, bool, Task> move =
        plugin.GetIpcSubscriber<Vector3, bool, Task>(Prefix + "MoveTo");
    private readonly ICallGateSubscriber<Task> stop = plugin.GetIpcSubscriber<Task>(Prefix + "StopAsync");

    public bool Available => mesh.HasFunction && ready.HasFunction && fly.HasFunction && owned.HasFunction
        && pathing.HasFunction && moving.HasFunction && floor.HasFunction && move.HasFunction && stop.HasFunction;
    public bool Ready => ready.InvokeFunc();
    public bool CanFly => fly.InvokeFunc();
    public bool Busy => pathing.InvokeFunc() || moving.InvokeFunc();
    public bool OwnsRoute => owned.InvokeFunc();
    public MeshStatus Mesh() => mesh.InvokeFunc();
    public Vector3? Floor(Vector3 point, float radius) => floor.InvokeFunc(point, true, radius);
    public Task Move(Vector3 point, bool fly) => move.InvokeFunc(point, fly);
    public Task Stop() => stop.InvokeFunc();
}
