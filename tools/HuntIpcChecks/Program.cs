using System.Numerics;
using System.Reflection;
using AutomaticHunting;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

static void Check(bool success, string message)
{
    if (!success) throw new InvalidOperationException(message);
}

var api = typeof(IDalamudPluginInterface).Assembly.GetName().Version;
Check(api?.Major == 15, $"Expected Dalamud API 15, found {api}.");

var marker = new Vector3(-32, 0, 57);
var ground = new Vector3(-33, 19, 57);
MeshStatus mesh = (1187u, true, false, true, false, .625f);
var movement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

// This is an independent contract. No live plugin, host, bridge or game services.
var gates = new Dictionary<string, (Type Type, object? Result, object?[] Arguments)>(StringComparer.Ordinal)
{
    ["GetMeshStatus"] = (typeof(ICallGateSubscriber<MeshStatus>), mesh, []),
    ["IsReady"] = (typeof(ICallGateSubscriber<bool>), true, []),
    ["CanFly"] = (typeof(ICallGateSubscriber<bool>), false, []),
    ["IsPathingForCaller"] = (typeof(ICallGateSubscriber<bool>), false, []),
    ["IsPathing"] = (typeof(ICallGateSubscriber<bool>), false, []),
    ["IsMoving"] = (typeof(ICallGateSubscriber<bool>), true, []),
    ["GetFloor"] = (typeof(ICallGateSubscriber<Vector3, bool, float, Vector3?>), null, [marker, true, 2.5f]),
    ["MoveTo"] = (typeof(ICallGateSubscriber<Vector3, bool, Task>), movement.Task, [ground, true]),
    ["StopAsync"] = (typeof(ICallGateSubscriber<Task>), stopping.Task, []),
};
var subscriptions = new HashSet<string>(StringComparer.Ordinal);
var calls = new List<string>();
string? missing = null;
var plugin = (IDalamudPluginInterface)GateProxy.For(typeof(IDalamudPluginInterface), (method, args) =>
{
    const string prefix = "MappingTheRealm.";
    if (method.Name != nameof(IDalamudPluginInterface.GetIpcSubscriber) || args is not [string channel]
        || !channel.StartsWith(prefix, StringComparison.Ordinal))
        throw new InvalidOperationException($"Unexpected plugin call {method.Name} {args.FirstOrDefault()}");
    string key = channel[prefix.Length..];
    Check(gates.TryGetValue(key, out var gate) && method.ReturnType == gate.Type, $"Invalid subscription {channel}.");
    Check(subscriptions.Add(key), $"Duplicate subscription {channel}.");
    return GateProxy.For(method.ReturnType, (member, values) =>
    {
        if (member.Name == "get_HasFunction") return missing != key;
        Check(member.Name == "InvokeFunc" && missing != key, $"Invalid invocation {channel}.");
        var contract = gates[key];
        Check(values.SequenceEqual(contract.Arguments), $"Arguments differ for {channel}.");
        calls.Add(key);
        return contract.Result;
    });
});

var ipc = new HuntMappingIpc(plugin);
var flight = new HuntFlight(ipc);
Check(subscriptions.SetEquals(gates.Keys) && ipc.Available, "Expected all nine native MTR endpoints.");
foreach (var key in gates.Keys)
{
    missing = key;
    Check(!ipc.Available && !flight.Ready(mesh.TerritoryId, mesh.TerritoryId), $"Missing {key} must block flight.");
    missing = null;
    Check(ipc.Available, $"Restoring {key} must restore availability without recreating subscribers.");
}
Check(calls.Count == 0, "Probing availability must not invoke any endpoint.");
Check(ipc.Mesh() == mesh && ipc.Ready && !ipc.CanFly && !ipc.OwnsRoute && ipc.Busy, "Unexpected status or motion.");
Check(ipc.Floor(marker, 2.5f) == null, "A floor miss must stay null.");
Check(ipc.Move(ground, true) == movement.Task && ipc.Stop() == stopping.Task, "Do not replace the pending IPC tasks.");
Check(!movement.Task.IsCompleted && !stopping.Task.IsCompleted, "The provider owns completion.");
Check(calls.SequenceEqual(gates.Keys), "Every wrapper must call its own endpoint exactly once.");
movement.SetResult();
stopping.SetResult();

void SetResult(string key, object result) => gates[key] = gates[key] with { Result = result };

// Exercise the real flight dispatcher on the same subscribers after provider recovery.
using var session = new CancellationTokenSource();
bool Begin() => flight.Begin(mesh.TerritoryId, mesh.TerritoryId, true, marker, HuntGoal.MapFlag, session.Token);
calls.Clear();
Check(!Begin(), "Ground-only mesh must block flight.");
SetResult("GetMeshStatus", mesh with { FlightReady = true });
Check(!Begin(), "Flight permission must be checked separately.");
SetResult("CanFly", true);
Check(!Begin(), "Foreign movement must block departure.");
SetResult("IsMoving", false);
SetResult("IsPathing", true);
Check(!Begin(), "A pending foreign path must block departure.");
Check(!calls.Any(name => name is "MoveTo" or "StopAsync" or "GetFloor"), "Rejected starts may not alter another route.");
SetResult("IsPathing", false);
var flying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var draining = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
gates["GetFloor"] = (gates["GetFloor"].Type, ground, [marker with { Y = 1024f }, true, 5f]);
SetResult("MoveTo", flying.Task);
SetResult("StopAsync", draining.Task);
Check(Begin() && flight.Pending, "Expected a nonblocking flight to the resolved floor.");
SetResult("IsPathingForCaller", true);
var stopped = flight.Stop(session.Token);
Check(!stopped.IsCompleted && !Begin(), "Replacement must wait for the old flight to drain.");
draining.SetResult();
Check(!stopped.IsCompleted, "Stop acknowledgement alone must not release the old flight.");
flying.SetCanceled();
await stopped.WaitAsync(TimeSpan.FromSeconds(5));
Check(!flight.Pending && calls.Count(n => n == "MoveTo") == 1 && calls.Count(n => n == "StopAsync") == 1,
    "Expected exactly one departure and one owned stop.");
SetResult("IsPathingForCaller", false);
SetResult("GetMeshStatus", mesh with { FlightReady = false });
SetResult("CanFly", false);
gates["MoveTo"] = (gates["MoveTo"].Type, Task.CompletedTask, [ground, false]);
calls.Clear();
Check(flight.Begin(mesh.TerritoryId, mesh.TerritoryId, true, marker, HuntGoal.MapFlag, session.Token, false)
      && !calls.Contains("CanFly") && calls.Count(n => n == "MoveTo") == 1, "Ground-only MoveTo must not demand flight.");
Console.WriteLine($"PASS Dalamud {api} - 9 native MTR channels, loss and recovery, status, floor, flight and stop.");

public class GateProxy : DispatchProxy
{
    private Func<MethodInfo, object?[], object?>? handler;

    public static object For(Type service, Func<MethodInfo, object?[], object?> callback)
    {
        object proxy = Create(service, typeof(GateProxy));
        ((GateProxy)proxy).handler = callback;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method == null || handler == null) throw new InvalidOperationException("Invalid proxy invocation.");
        return handler(method, args ?? []);
    }
}
