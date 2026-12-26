#nullable enable
using System.Numerics;
using AutomaticHunting;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

internal static class HuntFlightTests
{
    private const uint Zone = 815;
    private static readonly Vector3 Point = new(-178.125f, 42.75f, 350.375f);
    private static readonly Vector3 Flag = Point with { Y = 0 };
    private static readonly Vector3 Hover = Point with { Y = Point.Y + 20 };
    private static readonly MeshStatus Loaded = (Zone, true, true, false, false, 1f);

    private sealed class Mapping : IHuntMapping
    {
        public bool Available { get; set; } = true;
        public bool Ready { get; set; } = true;
        public bool CanFly { get; set; } = true;
        public bool Busy { get; set; }
        public bool OwnsRoute { get; set; } = true;
        public MeshStatus Status = Loaded;
        public Vector3? Projected = Point;
        public Action? OnFloor;
        public List<(Vector3 Origin, float Radius)> Probes = [];
        public List<Vector3> Moves = [];
        public Task Flight = Task.CompletedTask;
        public Task StopAck = Task.CompletedTask;
        public int Stops;

        public MeshStatus Mesh() => Status;
        public Vector3? Floor(Vector3 point, float radius)
        {
            Probes.Add((point, radius));
            OnFloor?.Invoke();
            return Projected;
        }
        public bool LastFly;
        public Task Move(Vector3 point, bool fly)
        {
            LastFly = fly;
            Moves.Add(point);
            return Flight;
        }
        public Task Stop()
        {
            Stops++;
            return StopAck;
        }
    }

    internal static async Task Run(Action<bool, string> check)
    {
        ProvidersAndReadiness(check);
        Destinations(check);
        RecoveryAndMarkSearch(check);
        await Correction(check, stopFirst: false);
        await Correction(check, stopFirst: true);
        await ExternalRoute(check);
        await Failures(check);
    }

    private static void RecoveryAndMarkSearch(Action<bool, string> check)
    {
        var ipc = new Mapping();
        var flight = new HuntFlight(ipc);
        var recovery = new NavigationTravelRecovery();
        var now = DateTime.UnixEpoch;
        recovery.Begin(new NavigationRecoveryDestination(Zone, Flag, true));
        check(recovery.Observe(Zone, true, false, false, true, now, true).StopOldPath, "stop during transfer");
        ipc.Status = Loaded with { TerritoryId = Zone + 1 };
        NavigationRecoveryStep Step(int ms) => recovery.Observe(Zone, false, true, flight.Ready(Zone, Zone),
            flight.Pending, now.AddMilliseconds(ms));
        check(Step(3000).Restart == null && Step(5000).Restart == null, "old mesh cannot resume manual route");
        ipc.Status = Loaded;
        check(Step(5100).Restart == null && Step(6099).Restart == null, "one stable second after new mesh");
        var restart = Step(6100).Restart;
        check(restart is { ManualFlag: true, IsMapFlag: true } && restart.Value.Position == Flag, "restore exact saved flag");
        var saved = restart.GetValueOrDefault();
        check(flight.Begin(saved.TerritoryType, Zone, true, saved.Position, HuntGoal.MapFlag, default) &&
            ipc.Moves.SequenceEqual(new[] { Point }) && Step(7200).Restart == null, "restart once on correct floor");
        var search = new AMarkArrivalSearch();
        check(!AMarkSearchPolicy.ShouldScan(201, 200) && AMarkSearchPolicy.ShouldScan(200, 200), "unchanged search radius");
        check(search.Observe(8, now) == AMarkArrivalState.BeginWait &&
              search.Observe(8, now.AddSeconds(4.9)) == AMarkArrivalState.Waiting &&
              search.Observe(8, now.AddSeconds(5)) == AMarkArrivalState.Expired, "retain five second arrival scan");
        recovery.Begin(new NavigationRecoveryDestination(Zone, Flag, false));
        recovery.UpdateDestination(Zone, Hover);
        recovery.Observe(Zone, true, false, false, false, now);
        Step(100);
        var resume = Step(1100).Restart;
        check(resume is { ManualFlag: false, IsMapFlag: false } && resume.Value.Position == Hover, "do not reinterpret S hover as a flag");
        check(flight.Begin(Zone, Zone, true, resume.GetValueOrDefault().Position, HuntGoal.WorldPosition, default) &&
              ipc.Moves[^1] == Hover && ipc.Probes.Count == 1, "S hover resumes without lowering the endpoint");
    }

    private static void ProvidersAndReadiness(Action<bool, string> check)
    {
        foreach (var mtr in new[] { false, true })
        foreach (var vnav in new[] { false, true })
        {
            var auto = HuntFlight.Select(NavigationPreference.Auto, mtr, vnav);
            check(auto == (!mtr && vnav ? NavigationPreference.Vnavmesh : NavigationPreference.MappingTheRealm),
                $"auto selection with MTR={mtr}, vnav={vnav}");
            foreach (var forced in new[] { NavigationPreference.Vnavmesh, NavigationPreference.MappingTheRealm })
                check(HuntFlight.Select(forced, mtr, vnav) == forced, $"honor explicit {forced} with MTR={mtr}, vnav={vnav}");
        }

        var ipc = new Mapping();
        var route = new HuntFlight(ipc);
        bool Try(uint target = Zone, uint current = Zone, bool mounted = true)
            => route.Begin(target, current, mounted, Flag, HuntGoal.MapFlag, default);
        check(!Try(0, 0) && !Try(Zone, Zone + 1), "no territory or wrong destination");
        ipc.Available = false;
        check(!Try(), "MTR absent or required gates missing");
        ipc.Available = true;
        ipc.Ready = false;
        check(!Try(), "provider still loading");
        ipc.Ready = true;
        ipc.Status = Loaded with { TerritoryId = Zone - 1 };
        check(!Try(), "previous territory mesh");
        ipc.Status = Loaded with { GroundReady = false };
        check(!Try(), "flight volume without ground mesh cannot resolve a flag");
        ipc.Status = Loaded with { FlightReady = false };
        check(!Try(), "ground mesh without flight volume");
        ipc.Status = Loaded;
        ipc.CanFly = false;
        check(!Try(), "zone flight access unavailable");
        ipc.CanFly = true;
        check(route.Ready(Zone, Zone) && !Try(mounted: false), "ready before summoning the mount, no flight yet");
        ipc.Busy = true;
        check(!Try() && !route.Pending, "do not interrupt a busy provider");
        check(ipc.Probes.Count == 0 && ipc.Moves.Count == 0 && ipc.Stops == 0, "rejected flights have no side effects");
        ipc.Busy = false;
        check(Try() && !route.Pending && ipc.LastFly, "recovered provider accepts the first flight");
        ipc.Status = Loaded with { FlightReady = false };
        ipc.CanFly = false;
        check(route.Ready(Zone, Zone, false) && !route.Ready(Zone, Zone), "ground navigation needs no flight data");
        check(route.Begin(Zone, Zone, false, Flag, HuntGoal.MapFlag, default, false) && !ipc.LastFly,
            "ground-only movement bypasses flight permission");
        ipc.Status = Loaded with { GroundReady = false };
        check(!route.Begin(Zone, Zone, true, Flag, HuntGoal.MapFlag, default, false), "ground navigation still requires ground data");
        var orphan = new TaskCompletionSource();
        ipc.Status = Loaded;
        ipc.Flight = orphan.Task;
        check(route.Begin(Zone, Zone, true, Point, HuntGoal.Landing, default, false) && route.Pending, "ground route pending before unload");
        route.Unloaded();
        check(!route.Pending && ipc.Stops == 0, "do not carry an unloaded plugin task into the next session");
        orphan.SetException(new Exception("unload"));
        route.Check(default);
    }

    private static void Destinations(Action<bool, string> check)
    {
        var ipc = new Mapping();
        var route = new HuntFlight(ipc);
        bool Start(Vector3 p, HuntGoal goal) => route.Begin(Zone, Zone, true, p, goal, default);
        foreach (var y in new[] { 0f, -500f })
        {
            check(Start(Flag with { Y = y }, HuntGoal.MapFlag), $"resolve unknown flag Y={y}");
            check(ipc.Probes[^1] == (Flag with { Y = 1024 }, 5f) && ipc.Moves[^1] == Point,
                "preserve fractional signed XZ and use actual floor elevation");
        }

        int moves = ipc.Moves.Count;
        foreach (var invalid in new Vector3?[] { null, Point with { X = float.NaN }, Point + new Vector3(4, 0, 4) })
        {
            ipc.Projected = invalid;
            check(!Start(Flag, HuntGoal.MapFlag), "reject missing, invalid or horizontally remote floor");
        }
        check(!Start(Hover with { Y = float.PositiveInfinity }, HuntGoal.Hover) &&
              !Start(Flag with { Z = float.NaN }, HuntGoal.MapFlag) && ipc.Moves.Count == moves, "never dispatch invalid coordinates");

        ipc.Projected = Point + new Vector3(1.5f, 3, -2);
        check(Start(Point, HuntGoal.Landing) && ipc.Moves[^1] == ipc.Projected, "same-level A landing at tolerance boundary");
        check(ipc.Probes[^1] == (Point + 3 * Vector3.UnitY, 2.5f), "A landing probes the local level");
        foreach (var wrongFloor in new[] { Point + 4 * Vector3.UnitY, Point - 4 * Vector3.UnitY, Point + 3 * Vector3.UnitX })
        {
            ipc.Projected = wrongFloor;
            check(Start(Point, HuntGoal.Landing) && ipc.Moves[^1] == Point, "never snap a known target to a roof, basement or distant ledge");
        }
        int probes = ipc.Probes.Count;
        check(Start(Hover, HuntGoal.Hover) && ipc.Moves[^1] == Hover, "retain S hover altitude");
        check(Start(Flag, HuntGoal.WorldPosition) && ipc.Moves[^1] == Flag, "zero elevation is valid for a known world position");
        check(ipc.Probes.Count == probes, "hover and known world positions bypass projection");
        check(!HuntFlight.AtHeight(true, Point, Hover) && !HuntFlight.AtHeight(true, Hover, Point), "horizontal arrival cannot substitute for altitude");
        check(HuntFlight.AtHeight(true, Point + 3 * Vector3.UnitY, Point) && HuntFlight.AtHeight(false, Point, Hover), "height tolerance and legacy behavior");
    }

    private static async Task Correction(Action<bool, string> check, bool stopFirst)
    {
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var oldMove = new TaskCompletionSource();
        var ack = new TaskCompletionSource();
        var ipc = new Mapping { Flight = oldMove.Task, StopAck = ack.Task };
        var route = new HuntFlight(ipc);
        var updated = Flag + 30 * Vector3.UnitX;
        var marks = new LeaderFlagFilter();
        check(marks.Observe(Zone, 3, Flag, 0, false) == FlagDecision.New, "accept initial leader flag");
        check(route.Begin(Zone, Zone, true, Flag, HuntGoal.MapFlag, first.Token) && route.Pending, "start without waiting for arrival");
        check(marks.Observe(Zone, 3, Flag + Vector3.UnitZ, 500, false) == FlagDecision.Nearby &&
              marks.Observe(Zone, 3, updated, 1400, true) == FlagDecision.Protected &&
              marks.Observe(Zone, 3, updated, 2500, false) == FlagDecision.Correction, "accept real correction within 60 seconds outside A combat");
        check(!route.NeedsStop(Zone) && route.NeedsStop(Zone + 1), "detect territory loss");
        first.Cancel();
        check(route.NeedsStop(Zone), "detect cancellation from leader correction");
        var drain = route.Stop(first.Token);
        check(route.Draining && !route.Stop(first.Token).IsCompleted && ipc.Stops == 1, "coalesce duplicate stops");
        if (stopFirst) ack.SetResult(); else oldMove.SetCanceled();
        check(!drain.IsCompleted && route.Pending && !route.Begin(Zone, Zone, true, updated, HuntGoal.MapFlag, second.Token),
            "wait for both cancellation and stop acknowledgement");
        if (stopFirst) oldMove.SetCanceled(); else ack.SetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(2));
        check(!route.Pending && !route.Draining && ipc.Moves.Count == 1, "drain does not dispatch deferred movement");
        var freshMove = new TaskCompletionSource();
        ipc.Flight = freshMove.Task;
        ipc.Projected = updated with { Y = 87 };
        check(route.Begin(Zone, Zone, true, updated, HuntGoal.MapFlag, second.Token) && ipc.Moves[^1] == ipc.Projected,
            "only the corrected marker may restart navigation");
        check(route.Stop(first.Token).IsCompletedSuccessfully && route.Pending && ipc.Stops == 1, "late old cleanup cannot cancel replacement");
        freshMove.SetResult();
        route.Check(second.Token);
        check(!route.Pending && !route.NeedsStop(0) && route.Stop(second.Token).IsCompletedSuccessfully && ipc.Stops == 1,
            "completed destination no longer owns navigation");
    }

    private static async Task ExternalRoute(Action<bool, string> check)
    {
        foreach (bool stillLoaded in new[] { true, false })
        {
            var mine = new TaskCompletionSource();
            var ipc = new Mapping { Flight = mine.Task };
            var route = new HuntFlight(ipc);
            check(route.Begin(Zone, Zone, true, Hover, HuntGoal.Hover, default), "begin own flight");
            ipc.Available = stillLoaded;
            ipc.OwnsRoute = !stillLoaded;
            var drain = route.Stop();
            check(!drain.IsCompleted && ipc.Stops == 0, "never call stop on another owner or unloaded provider");
            mine.SetCanceled();
            await drain.WaitAsync(TimeSpan.FromSeconds(2));
            check(!route.Pending, "detached job cancellation drained");
        }
    }

    private static async Task Failures(Action<bool, string> check)
    {
        using var source = new CancellationTokenSource();
        var ipc = new Mapping { OnFloor = source.Cancel };
        var route = new HuntFlight(ipc);
        bool Begin(CancellationToken token) => route.Begin(Zone, Zone, true, Flag, HuntGoal.MapFlag, token);
        foreach (var phase in new[] { "during projection", "before projection" })
        {
            try { Begin(source.Token); check(false, $"expected cancellation {phase}"); }
            catch (OperationCanceledException ex) { check(ex.CancellationToken == source.Token, $"token identity {phase}"); }
        }
        check(ipc.Probes.Count == 1 && ipc.Moves.Count == 0, "cancel before dispatch even after a successful projection");
        ipc.OnFloor = null;
        foreach (bool cancel in new[] { false, true })
        foreach (bool immediate in new[] { false, true })
        {
            var job = new TaskCompletionSource();
            ipc.Flight = job.Task;
            var cause = new Exception("No route");
            void Fail() { if (cancel) job.SetCanceled(); else job.SetException(cause); }
            if (immediate) Fail();
            try
            {
                var accepted = Begin(default);
                if (!immediate)
                {
                    check(accepted && route.Pending, "monitor an accepted flight");
                    Fail();
                    route.Check(default);
                }
                check(false, "a failed or cancelled flight must not report arrival");
            }
            catch (InvalidOperationException ex)
            {
                check((cancel ? ex.InnerException == null : ex.InnerException == cause) && !route.Pending,
                    $"propagate provider failure, cancelled={cancel}, immediate={immediate}");
            }
            await route.Stop().WaitAsync(TimeSpan.FromSeconds(2));
        }
        check(ipc.Stops == 0, "never stop an already failed flight");
    }
}
