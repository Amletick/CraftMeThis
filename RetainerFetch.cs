using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Dalamud.Game.ClientState.Conditions;

namespace CraftMeThis;

/// <summary>
/// "Сначала ретейнеры": before any farming or buying, take what the cart needs out of the retainers.
/// Vulcan already knows how to withdraw (GatherBuddy.Crafting.RetainerTaskExecutor: bell → retainer list → each
/// retainer → retrieve → quit), but it only looks for a summoning bell among the objects around the character, so from
/// the open world it never starts. Here: ask Vulcan's RetainerItemQuery what the retainers hold; if a bell is not in
/// reach, "/li inn" (Lifestream, inn rooms always have a bell); then run the executor on just those items.
/// Retainer contents come from Allagan Tools (Vulcan's own requirement for retainer withdrawals).
/// </summary>
public sealed class RetainerFetch
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private enum Step { Travel, Withdraw }

    private readonly Plugin p;
    private Step step;
    private DateTime stepAt;
    private object? executor;
    private Dictionary<uint, int> want = new();
    private Dictionary<uint, int> before = new();

    public bool Running { get; private set; }
    public string Now { get; private set; } = "";

    public RetainerFetch(Plugin plugin) => p = plugin;

    private Type? Query => p.Vulcan.GbrType("GatherBuddy.Crafting.RetainerItemQuery");
    private Type? Exec => p.Vulcan.GbrType("GatherBuddy.Crafting.RetainerTaskExecutor");

    /// <summary>How many of an item all retainers hold, as Vulcan sees it (0 when unknown).</summary>
    public int RetainerCount(uint itemId)
    {
        try { return Query?.GetMethod("GetTotalCount", Any, new[] { typeof(uint) })?.Invoke(null, new object[] { itemId }) is int n ? n : 0; }
        catch { return 0; }
    }

    private bool BellInReach()
    {
        try { return Exec?.GetMethod("FindNearestBellForNavigation", Any, Type.EmptyTypes)?.Invoke(null, null) != null; }
        catch { return false; }
    }

    private static bool LifestreamBusy()
    {
        try { return Plugin.Pi.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc(); }
        catch { return false; }
    }

    /// <param name="needs">Item → total amount the run needs in the bags.</param>
    /// <returns>false when there is nothing to fetch (or no way to): the run just goes on.</returns>
    public bool Begin(Dictionary<uint, int> needs)
    {
        Running = false;
        executor = null;
        if (Query == null || Exec == null) return false;
        want = new();
        foreach (var (id, need) in needs)
        {
            var missing = need - Plugin.BagCount(id);
            if (missing <= 0) continue;
            var held = RetainerCount(id);
            if (held > 0) want[id] = need; // total need: the executor subtracts what is already in the bags
        }
        if (want.Count == 0) return false;
        before = want.Keys.ToDictionary(id => id, Plugin.BagCount);
        Running = true;
        var list = string.Join(", ", want.Select(kv => $"{p.Planner.ItemName(kv.Key)} ×{Math.Min(kv.Value - Plugin.BagCount(kv.Key), RetainerCount(kv.Key))}"));
        if (BellInReach())
        {
            StartExecutor();
            Now = $"Забираю у ретейнеров: {list}.";
        }
        else
        {
            p.RunCommand("/li inn");
            step = Step.Travel;
            stepAt = DateTime.UtcNow;
            Now = $"У ретейнеров есть нужное ({list}) — иду в гостиницу к колоколу (Lifestream).";
        }
        return true;
    }

    private void StartExecutor()
    {
        try
        {
            var demandType = p.Vulcan.GbrType("GatherBuddy.Crafting.IngredientQualityDemand")!;
            var quality = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(uint), demandType))!;
            executor = Activator.CreateInstance(Exec!, new object?[] { new Dictionary<uint, int>(want), quality, null });
            step = Step.Withdraw;
            stepAt = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            Finish($"Не смог запустить забор у ретейнеров в Vulcan: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}");
        }
    }

    /// <summary>Called every frame while the phase runs: the executor works the game windows step by step.</summary>
    public void FrameTick()
    {
        if (!Running || step != Step.Withdraw || executor == null) return;
        try
        {
            var res = executor.GetType().GetMethod("Tick", Any, Type.EmptyTypes)!.Invoke(executor, null)?.ToString();
            if (res is "Done" or "Abort") Done(res == "Abort");
        }
        catch (Exception ex)
        {
            Finish($"Забор у ретейнеров упал: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}");
        }
    }

    /// <summary>Once a second: travel to the inn, time limits.</summary>
    public void Tick(DateTime now)
    {
        if (!Running) return;
        if (step == Step.Travel)
        {
            var moving = LifestreamBusy() || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51]
                         || Plugin.Condition[ConditionFlag.Casting];
            if (!moving && BellInReach())
            {
                StartExecutor();
                Now = "У колокола — забираю у ретейнеров…";
                return;
            }
            if (now - stepAt > TimeSpan.FromMinutes(4))
                Finish("Не добрался до колокола за 4 минуты (Lifestream «/li inn») — иду дальше без ретейнеров.");
            return;
        }
        Now = $"Забираю у ретейнеров: {string.Join(", ", want.Select(kv => $"{p.Planner.ItemName(kv.Key)} {Plugin.BagCount(kv.Key)}/{kv.Value}"))}";
        if (now - stepAt > TimeSpan.FromMinutes(10)) Finish("Забор у ретейнеров идёт дольше 10 минут — бросаю, иду дальше.");
    }

    private void Done(bool aborted)
    {
        var got = want.Keys.Where(id => Plugin.BagCount(id) > before.GetValueOrDefault(id))
                      .Select(id => $"{p.Planner.ItemName(id)} +{Plugin.BagCount(id) - before.GetValueOrDefault(id)}").ToList();
        Finish(got.Count > 0
            ? $"Забрал у ретейнеров: {string.Join(", ", got)}."
            : aborted ? "Vulcan прервал забор у ретейнеров — ничего не взял." : "У ретейнеров ничего не взял (уже было в сумке или не нашлось).");
    }

    private void Finish(string why)
    {
        Running = false;
        executor = null;
        Now = why;
        Plugin.Chat.Print($"[CraftMeThis] {why}");
    }

    /// <summary>Watchdog / manual stop: let go of the windows the executor may have open.</summary>
    public void Stop(string why = "Забор у ретейнеров остановлен.")
    {
        if (!Running) return;
        Finish(why);
    }
}
