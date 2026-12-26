using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;

namespace AutomaticHunting;

public sealed partial class AutomaticHunting
{
    private HuntMappingIpc mapping;
    private HuntFlight flight;
    private volatile bool refreshNavigation;
    private int providerUnloaded;
    private bool selectWhenIdle;
    private long checkAgain;
    private long nextRecoveryCheck;
    private uint recoveryTerritory;
    private bool recoveryReady;
    private volatile bool navigationDisposed;
    private NavigationPreference lastPreference;
    private static AutomaticHunting? navigationInstance;
    private static volatile bool useMtr;

    internal static string NavigationName => useMtr ? "MappingTheRealm 2.0" : "vnavmesh";
    internal static bool NavigationAvailable { get; private set; }
    internal static bool NavigationBusy => navigationInstance is { } p &&
        (p.flight.Pending || p.IsNavigating || p.IsRecoveringAfterTravel || p.CrossWorldInProgress ||
         p.field_33 || p.SMonitor is { Finished: false });

    private void InitializeNavigation()
    {
        Method_44();
        mapping = new HuntMappingIpc(PluginInterface);
        flight = new HuntFlight(mapping);
        navigationInstance = this;
        PluginInterface.ActivePluginsChanged += NavigationPluginsChanged;
        RefreshNavigation();
    }

    private void NavigationPluginsChanged(IActivePluginsChangedEventArgs args)
    {
        foreach (string name in args.AffectedInternalNames)
        {
            if (name is not ("MappingTheRealm" or "vnavmesh")) continue;
            if (args.Kind == PluginListInvalidationKind.Unloaded && (name == "MappingTheRealm") == useMtr)
                Interlocked.Exchange(ref providerUnloaded, 1);
            refreshNavigation = true;
        }
    }

    private void RefreshNavigation()
    {
        refreshNavigation = false;
        if (Interlocked.Exchange(ref providerUnloaded, 0) != 0)
        {
            if (useMtr) flight.Unloaded();
            if (IsNavigating || IsRecoveringAfterTravel)
            {
                StopNavigation(stopPath: false);
                PrintEcho("尋路插件已卸載，已取消原路線");
            }
        }
        bool mtr = false, vnav = false;
        bool initializing = false;
        foreach (var plugin in PluginInterface.InstalledPlugins)
        {
            if (!plugin.IsLoaded) continue;
            if (plugin.InternalName == "MappingTheRealm" && plugin.Version.Major >= 2)
            {
                mtr = mapping.Available;
                initializing |= !mtr;
            }
            if (plugin.InternalName == "vnavmesh")
            {
                vnav = field_24?.HasFunction == true && field_25?.HasFunction == true &&
                    field_26?.HasFunction == true && recoveryPathfindInProgress?.HasFunction == true;
                initializing |= !vnav;
            }
        }

        lastPreference = Config.NavigationProvider;
        checkAgain = initializing ? Environment.TickCount64 + 5000 : 0;
        bool next = HuntFlight.Select(lastPreference, mtr, vnav) == NavigationPreference.MappingTheRealm;
        selectWhenIdle = next != useMtr && NavigationBusy;
        if (!selectWhenIdle) useMtr = next;
        NavigationAvailable = useMtr ? mtr : vnav;
    }

    private void TickNavigation()
    {
        if (refreshNavigation || lastPreference != Config.NavigationProvider ||
            (selectWhenIdle && !NavigationBusy) || (checkAgain != 0 && Environment.TickCount64 >= checkAgain))
            RefreshNavigation();
        if (useMtr && flight.Pending && flight.NeedsStop(Method_116())) ClearOldNavigationPath();
    }

    private void DisposeNavigation()
    {
        navigationDisposed = true;
        PluginInterface.ActivePluginsChanged -= NavigationPluginsChanged;
        if (useMtr) ClearOldNavigationPath();
        navigationInstance = null;
    }

    // During zone changes the game may render many frames before the new
    // mesh exists. Only recheck a waiting route four times per second.
    private bool RecoveryReadyForRestart(uint target)
    {
        if (!useMtr) return RecoveryMeshReady(target);
        long now = Environment.TickCount64;
        if (target != recoveryTerritory || now >= nextRecoveryCheck)
        {
            recoveryTerritory = target;
            nextRecoveryCheck = now + 250;
            recoveryReady = RecoveryMeshReady(target);
        }
        return recoveryReady;
    }

    private void PrintMappingStatus()
    {
        if (!useMtr || navigationDisposed || !NavigationAvailable) return;
        try
        {
            var mesh = mapping.Mesh();
            uint here = Method_116();
            if (here == 0 || here != mesh.TerritoryId || !mapping.Ready)
            {
                PrintEcho("MTR 正在等待當前地圖資料");
                return;
            }
            string ground = mesh.GroundReady ? "就緒" : "未就緒";
            string sky = mesh.FlightReady ? "就緒" : "未就緒";
            PrintEcho($"MTR 地圖 {here} / 地面 {ground} / 飛行 {sky}");
        }
        catch (Exception ex)
        {
            refreshNavigation = true;
            Log.Debug(ex, "MTR 地圖狀態暫時無法取得");
            PrintEcho("目前無法取得 MTR 地圖狀態");
        }
    }

    private bool StartHuntPoint(Vector3 point, HuntGoal goal, CancellationToken token, uint territory = 0)
    {
        token.ThrowIfCancellationRequested();
        if (navigationDisposed || !NavigationAvailable || !Config.AutomationEnabled) return false;
        if (useMtr)
        {
            uint current = Method_116();
            if (Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51] ||
                ObjectTable.LocalPlayer is not { IsDead: false }) return false;
            if (territory == 0)
            {
                lock (field_53) territory = navigationTravelRecovery.DestinationTerritory;
            }
            return flight.Begin(territory == 0 ? current : territory, current, Condition[ConditionFlag.Mounted],
                point, goal, token, Config.UseFlightNavigation);
        }

        Vector3 next = Method_118(point) ?? point;
        if (goal == HuntGoal.Hover) next.Y = point.Y;
        return RecoveryMeshReady() && (field_25?.InvokeFunc(next, true) ?? false);
    }

    private Task<bool> FlyToHuntFlag(uint territory, Vector3 point, CancellationToken token) =>
        Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            if (navigationDisposed || !NavigationAvailable || !Config.AutomationEnabled || territory != Method_116()) return false;
            if (useMtr)
            {
                if (!StartHuntPoint(point, HuntGoal.MapFlag, token, territory)) return false;
                PrintEcho("開始導航: MTR 前往標點");
            }
            else
            {
                GlobalCommands.Process("/vnav flyflag");
                PrintEcho("開始導航: /vnav flyflag");
            }
            return true;
        });

    private Vector3? NavigationPosition(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (useMtr) flight.Check(token);
        return GetLocalPlayerPosition();
    }

    private async Task StopHuntPath(CancellationToken token)
    {
        Task completion = Task.CompletedTask;
        await Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            if (navigationDisposed) return;
            if (useMtr) completion = flight.Stop(token);
            else if (NavigationAvailable) GlobalCommands.Process("/vnav stop");
        });
        await completion.WaitAsync(TimeSpan.FromSeconds(5), token);
    }

    private async Task ReleaseFlight(CancellationToken token)
    {
        if (!useMtr || navigationDisposed) return;
        try
        {
            await Framework.RunOnFrameworkThread(() =>
            {
                if (!navigationDisposed) _ = flight.Stop(token);
            });
        }
        catch (Exception ex) { Log.Warning(ex, "MTR 清理導航失敗"); }
    }

    // Cross-world arrival and a manually started HP watcher must also be
    // cancelled by Stop and joined before a corrected mark starts flying.
    private async Task RunAuxiliaryNavigation(CancellationToken parent, Func<CancellationTokenSource, Task> work)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(parent);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (field_53)
        {
            if (source.IsCancellationRequested || navigationDisposed || !Config.AutomationEnabled) return;
            if (field_55 is { IsCompleted: false })
            {
                PrintEcho("已有導航工作進行中，請先停止目前工作");
                return;
            }
            field_54 = source;
            field_55 = finished.Task;
        }
        try
        {
            await work(source);
        }
        finally
        {
            await ReleaseFlight(source.Token);
            EndNavigationTravel(source);
            lock (field_53)
            {
                if (field_54 == source)
                {
                    field_54 = null;
                    field_55 = null;
                    field_56 = RecoveredType_8.field_116;
                }
            }
            finished.TrySetResult();
        }
    }
}
