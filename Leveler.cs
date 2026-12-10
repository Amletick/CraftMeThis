using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;

namespace CraftMeThis;

/// <summary>
/// Auto-leveling (beta), a port of the user's SND script job_leveler.lua v0.8:
///  * levels 1–14: Auto FATE Grind until the next quest threshold, then "/afg stop soft";
///  * 15+: one AutoDuty leveling dungeon at a time ("/autoduty cfg leveling Support|Trust_*" + "run 1"),
///    Trust first from 71, Support as fallback; if no dungeon lets the job in, autoequip and try once more;
///    after each dungeon "/autoduty autoequip", and "/autoduty gcturnin" when the bags run low on free slots;
///  * whenever the level crosses a class/job quest level: Questionable ("/qst start") until the character has been idle
///    for a while, then "/qst stop". If Questionable starts AutoDuty itself (MSQ leveling), everything is stopped.
///  * a stall watchdog: no movement, combat or casting for N minutes while AutoDuty "runs" → stop and retry.
/// Job quests are the fragile part (Questionable sometimes leaves them half done) — hence beta.
/// </summary>
public sealed class Leveler
{
    private static readonly int[] QuestLevels = { 1, 5, 10, 15, 20, 25, 30, 35, 40, 45, 50, 52, 54, 56, 58, 60, 63, 65, 68, 70,
                                                  72, 74, 76, 78, 80, 83, 85, 88, 90, 92, 94, 96, 98, 100 };

    private enum Step
    {
        Decide, QuestStart, QuestNext, Quests, QuestStop, Fates, FateStop, DungeonCfg, DungeonRun, DungeonEnter, DungeonIn,
        DungeonLeave, AfterEquip, AfterTurnIn, AfterEquip2, RetryEquip, Pause, VariantCfg, VariantRun,
    }

    private readonly Plugin p;
    private Step step = Step.Decide;
    private DateTime stepAt, t0;
    private DateTime? idleSince;
    private bool helperSeen;
    private uint jobId;
    private int lastQuestLevel;
    private int fateGoal;
    private List<string> modes = new();
    private int modeIndex, attempt;
    // Variant dungeon run (AutoDuty's "Variant" duty mode): one dungeon at a time, no leveling mode involved.
    private bool variant;
    private uint variantTerritory;
    private string variantName = "";
    private int variantFailLevel = -1;
    private Vector3? stallPos;
    private DateTime stallAt;
    private Step afterPause;

    public bool Running { get; private set; }
    public string Now { get; private set; } = "Не запущен.";
    public List<string> Log { get; } = new();

    public Leveler(Plugin plugin) => p = plugin;

    private Configuration C => p.Config;

    // ---------------------------------------------------------------- helpers

    private static int Level()
    {
        var job = Jobs.CurrentJob();
        return PlayerLevel(job);
    }

    private static int PlayerLevel(uint jobId)
    {
        var info = Plugin.Instance?.Jobs.GetAny(jobId);
        return info == null ? 0 : Jobs.Level(info);
    }

    private static bool InDuty => Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56];

    private static bool Busy =>
        Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51]
        || Plugin.Condition[ConditionFlag.Occupied] || Plugin.Condition[ConditionFlag.OccupiedInQuestEvent]
        || Plugin.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Plugin.Condition[ConditionFlag.Casting]
        || Plugin.Condition[ConditionFlag.Unconscious];

    private static bool InCombatOrCasting => Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Casting];

    private bool Idle => !Busy && !InDuty && !InCombatOrCasting && !moving;

    // Movement is sampled once per tick (one second apart).
    private Vector3 lastPos;
    private bool moving;
    private void SampleMovement()
    {
        var pos = Plugin.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        moving = Vector3.DistanceSquared(pos, lastPos) > 0.01f;
        lastPos = pos;
    }

    private static unsafe bool InFate()
    {
        var fm = FateManager.Instance();
        return fm != null && fm->CurrentFate != null;
    }

    private static unsafe int FreeSlots()
    {
        var im = InventoryManager.Instance();
        return im == null ? 99 : (int)im->GetEmptySlotsInBag();
    }

    private void Go(Step s, string now)
    {
        step = s;
        stepAt = DateTime.UtcNow;
        idleSince = null;
        helperSeen = false;
        if (now.Length > 0) Say(now);
    }

    private void Say(string text)
    {
        Now = text;
        Log.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        if (Log.Count > 200) Log.RemoveAt(Log.Count - 1);
        Plugin.Chat.Print($"[CraftMeThis · автоуровень] {text}");
    }

    private void Cmd(string c) => p.RunCommand(c);

    private void Stop(string why)
    {
        Running = false;
        QStop();
        if (!GcFarm.AutoDutyStopped()) Cmd("/autoduty stop");
        Say(why);
        p.LevelerFinished(why);
    }

    /// <summary>
    /// AutoDuty helper (autoequip, gcturnin): wait for it to start, then for it to stop and the character to idle 15 s.
    /// Watches the helper's own state (GcFarm.HelperRunning): AutoDuty.IsStopped stays true while the GC turn-in is still
    /// walking to the NPC, and the next command (autoequip) then broke the delivery (AutoRetainer TaskTimeoutException).
    /// </summary>
    private bool HelperDone(DateTime now, int maxMinutes, string helper)
    {
        var running = GcFarm.HelperRunning(helper);
        if (running == true || (running == null && !GcFarm.AutoDutyStopped())) helperSeen = true;
        var startWait = helper == "GCTurninHelper" ? 30 : 15;
        if (!helperSeen && now - stepAt < TimeSpan.FromSeconds(startWait)) return false;
        var stopped = running == null ? GcFarm.AutoDutyStopped() : running == false;
        if (stopped && Idle)
        {
            idleSince ??= now;
            if (now - idleSince >= TimeSpan.FromSeconds(15)) return true;
        }
        else idleSince = null;
        if (now - stepAt <= TimeSpan.FromMinutes(maxMinutes)) return false;
        Say("Служебное действие AutoDuty зависло — останавливаю его.");
        Cmd("/autoduty stop");
        return true;
    }

    private bool Stalled(DateTime now)
    {
        var pos = Plugin.Objects.LocalPlayer?.Position;
        if (pos == null) return false;
        if (stallPos == null || Vector3.DistanceSquared(pos.Value, stallPos.Value) > 4 || InCombatOrCasting)
        {
            stallPos = pos;
            stallAt = now;
            return false;
        }
        return now - stallAt > TimeSpan.FromMinutes(Math.Max(1, C.LevelStallMinutes));
    }

    private static bool QuestCrossed(int from, int to) => QuestLevels.Any(l => l > from && l <= to);

    // ---------------------------------------------------------------- "all classes" in steps

    /// <summary>Current step of the all-classes mode (e.g. 50, then 60, …); 0 outside that mode.</summary>
    public int Tier { get; private set; }

    /// <summary>Steps: LevelAllFrom, +LevelAllStep, … and LevelTarget as the last one.</summary>
    private IEnumerable<int> Tiers()
    {
        var step = Math.Max(1, C.LevelAllStep);
        var top = Math.Clamp(C.LevelTarget, 2, 100);
        for (var t = Math.Clamp(C.LevelAllFrom, 2, top); t < top; t += step) yield return t;
        yield return top;
    }

    /// <summary>
    /// One class per line that has a gearset: the job if its gearset exists (PLD rather than GLA), else the base class.
    /// Ordered by the job priority list (Jobs tab), then by id.
    /// </summary>
    public List<JobInfo> Roster()
    {
        var withGear = p.Jobs.AllCombat.Where(j => Jobs.Gearset(j.Id) >= 0).ToList();
        var order = C.Jobs.Select((pref, i) => (pref.JobId, i)).ToDictionary(x => x.JobId, x => x.i);
        int Rank(JobInfo j) => order.TryGetValue(j.Id, out var i) ? i
            : withGear.Where(o => p.Jobs.SameLine(o.Id, j.Id) && order.ContainsKey(o.Id)).Select(o => order[o.Id]).DefaultIfEmpty(1000).Min();
        return withGear.GroupBy(j => p.Jobs.LineOf(j.Id))
                       .Select(g => g.OrderByDescending(j => p.Jobs.Get(j.Id) != null).First())
                       .OrderBy(Rank).ThenBy(j => j.Id).ToList();
    }

    /// <summary>The lowest step some class is still below, and the class to level for it (the current one if it qualifies).</summary>
    private (JobInfo Job, int Tier)? PickNext()
    {
        var roster = Roster();
        foreach (var t in Tiers())
        {
            var below = roster.Where(j => PlayerLevel(j.Id) < t).ToList();
            if (below.Count == 0) continue;
            var keep = below.FirstOrDefault(j => p.Jobs.SameLine(j.Id, jobId));
            return (keep ?? below[0], t);
        }
        return null;
    }

    /// <summary>All-classes mode: switch to the next class (or the next step); false when every class is done.</summary>
    private bool AdvanceRoster()
    {
        if (PickNext() is not { } next) return false;
        var switching = !p.Jobs.SameLine(next.Job.Id, jobId);
        if (next.Tier != Tier) Say($"Ступень {next.Tier}: качаю все классы до {next.Tier}.");
        Tier = next.Tier;
        if (switching)
        {
            Say($"{p.Jobs.GetAny(jobId)?.Abbr} готов для ступени — переключаюсь на {next.Job.Abbr} {PlayerLevel(next.Job.Id)} → {Tier}.");
            jobId = next.Job.Id;
            lastQuestLevel = 0;
            equipTries = 0;
            lineCache.Clear();
        }
        return true;
    }

    // ---------------------------------------------------------------- quests of the class line (Questionable IPC)

    private List<(string Id, string Name, int Level)> questQueue = new();
    private readonly HashSet<string> questTried = new();
    private (string Id, string Name, int Level) currentQuest;
    private int equipTries;
    private uint lineCacheJob;
    private List<(string Id, string Name, int Level)> lineCache = new();

    private static bool Q(string ipc, string questId)
    {
        try { return Plugin.Pi.GetIpcSubscriber<string, bool>(ipc).InvokeFunc(questId); }
        catch { return false; }
    }

    private static bool QRunning()
    {
        try { return Plugin.Pi.GetIpcSubscriber<bool>("WigglyQuest.IsRunning").InvokeFunc(); }
        catch { return false; }
    }

    private static void QStop()
    {
        try { Plugin.Pi.GetIpcSubscriber<string, bool>("WigglyQuest.Stop").InvokeFunc("CraftMeThis"); }
        catch { Plugin.Commands.ProcessCommand("/qst stop"); }
    }

    /// <summary>
    /// Class and job quests of the leveled line (GLA + PLD, ACN + SMN + SCH…): quests whose "who can accept" category
    /// holds only classes of this line. Role quests (shared by several jobs) and relic quests are left out.
    /// Questionable's quest ids are the Quest row ids without the 0x10000 offset.
    /// </summary>
    private List<(string Id, string Name, int Level)> LineQuests()
    {
        if (lineCacheJob == jobId && lineCache.Count > 0) return lineCache;
        var jobsSheet = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>();
        var abbrs = jobsSheet.Where(j => j.RowId != 0).Select(j => j.Abbreviation.ExtractText()).Where(a => a.Length > 0).ToHashSet();
        var line = jobsSheet.Where(j => j.RowId != 0 && p.Jobs.SameLine(j.RowId, jobId)).Select(j => j.Abbreviation.ExtractText()).ToHashSet();
        var flags = typeof(Lumina.Excel.Sheets.ClassJobCategory).GetProperties()
                        .Where(pr => pr.PropertyType == typeof(bool) && abbrs.Contains(pr.Name)).ToList();
        var cats = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.ClassJobCategory>();
        var members = new Dictionary<uint, HashSet<string>>();
        HashSet<string> Members(uint cat)
        {
            if (members.TryGetValue(cat, out var m)) return m;
            object row = cats.GetRow(cat);
            return members[cat] = flags.Where(f => (bool)f.GetValue(row)!).Select(f => f.Name).ToHashSet();
        }
        lineCache = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Quest>()
            .Where(q => q.ClassJobCategory0.RowId > 1 && q.RowId > 0x10000)
            .Select(q => (q, m: Members(q.ClassJobCategory0.RowId)))
            .Where(x => x.m.Count > 0 && x.m.IsSubsetOf(line))
            .Select(x => ((x.q.RowId - 0x10000).ToString(), x.q.Name.ExtractText(), (int)x.q.ClassJobLevel[0]))
            .Where(x => x.Item2.Length > 0 && !x.Item2.Contains("Relic", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Item3).ThenBy(x => int.Parse(x.Item1))
            .ToList();
        lineCacheJob = jobId;
        return lineCache;
    }

    private static int NextQuestLevel(int lvl)
    {
        foreach (var l in QuestLevels) if (l > lvl) return Math.Min(l, 15);
        return 15;
    }

    // ---------------------------------------------------------------- control

    public void Start()
    {
        if (Running) return;
        jobId = Jobs.CurrentJob();
        Tier = 0;
        if (C.LevelAllClasses)
        {
            if (PickNext() is not { } first)
            {
                Say($"Все классы с гирсетами уже {C.LevelTarget}+ — качать нечего.");
                return;
            }
            jobId = first.Job.Id;
            Tier = first.Tier;
        }
        var job = p.Jobs.GetAny(jobId);
        if (job == null)
        {
            Say("Нужна боевая профа (не лимитированная). Стоп.");
            return;
        }
        Running = true;
        lastQuestLevel = 0; // the first pass always checks the available quests
        equipTries = 0;
        variant = false;
        variantFailLevel = -1;
        lineCache.Clear();
        Log.Clear();
        Say($"Старт: {job.Abbr} {Level()} → {C.LevelTarget}.");
        Cmd("/afg stop");
        Cmd("/qst stop");
        if (!GcFarm.AutoDutyStopped() && !InDuty) Cmd("/autoduty stop");
        Go(Step.Pause, "");
        afterPause = Step.Decide;
    }

    public void Stop() { if (Running) Stop("Остановлено вручную."); }

    // ---------------------------------------------------------------- loop

    public void Tick(DateTime now)
    {
        if (!Running) return;
        SampleMovement();
        var current = Jobs.CurrentJob();
        // GLA → PLD after the job quest is the same line: keep leveling the job. (Questionable may also put on the
        // base class for a class quest — that is the same line too; Decide puts the leveled job back on.)
        if (current != jobId && step is Step.Decide or Step.Pause && current != 0 && p.Jobs.SameLine(current, jobId)
            && p.Jobs.GetAny(current) is { } upgraded && Jobs.Gearset(current) >= 0 && PlayerLevel(current) >= PlayerLevel(jobId))
        {
            if (p.Jobs.Get(current) != null && p.Jobs.Get(jobId) == null)
                Say($"Класс стал джобой: теперь качаю {upgraded.Abbr} {Level()}.");
            jobId = current;
        }

        switch (step)
        {
            case Step.Pause:
                if (now - stepAt < TimeSpan.FromSeconds(3) || Busy) return;
                Go(afterPause, "");
                return;

            case Step.Decide:
            {
                // Questionable switches classes for quests accepted on another class (seen: GLA → WHM for quest 3267).
                if (!p.Jobs.SameLine(Jobs.CurrentJob(), jobId) || (Jobs.CurrentJob() != jobId && Jobs.Gearset(jobId) >= 0))
                {
                    var gs = Jobs.Gearset(jobId);
                    if (gs < 0 || equipTries >= 3)
                    {
                        Stop($"Не могу вернуть {p.Jobs.GetAny(jobId)?.Abbr}: {(gs < 0 ? "нет гирсета" : "гирсет не надевается")} — стоп.");
                        return;
                    }
                    equipTries++;
                    Jobs.Equip(gs);
                    Say($"Возвращаю {p.Jobs.GetAny(jobId)?.Abbr} (гирсет {gs + 1}).");
                    Go(Step.Pause, "");
                    afterPause = Step.Decide;
                    return;
                }
                equipTries = 0;
                var lvl = Level();
                if (QuestCrossed(lastQuestLevel, lvl))
                {
                    questQueue = LineQuests().Where(q => q.Level <= lvl).ToList();
                    questTried.Clear();
                    lastQuestLevel = lvl;
                    Go(Step.QuestNext, "");
                }
                else if (lvl >= (C.LevelAllClasses && Tier > 0 ? Tier : C.LevelTarget))
                {
                    if (!C.LevelAllClasses) { Stop($"Готово: {p.Jobs.GetAny(jobId)?.Abbr} {lvl}."); return; }
                    if (!AdvanceRoster()) { Stop($"Готово: все классы с гирсетами — {C.LevelTarget}."); return; }
                    Go(Step.Decide, ""); // Decide puts the next class's gearset on
                }
                else if (lvl < 15)
                {
                    fateGoal = NextQuestLevel(lvl);
                    Cmd("/afg start");
                    t0 = now;
                    Go(Step.Fates, $"Уровень {lvl} — FATE через Auto FATE Grind до {fateGoal}.");
                }
                else if (C.LevelVariant && lvl >= Math.Clamp(C.LevelVariantFrom, 2, 100) && lvl != variantFailLevel)
                {
                    Go(Step.VariantCfg, "");
                }
                else
                {
                    EnterDungeon();
                }
                return;
            }

            case Step.QuestNext:
            {
                if (now - stepAt < TimeSpan.FromSeconds(2) || Busy) return;
                // The next quest of this class line that is not done, obtainable and not locked.
                var next = questQueue.FirstOrDefault(q => !questTried.Contains(q.Id) && !Q("WigglyQuest.IsQuestComplete", q.Id)
                                                          && !Q("WigglyQuest.IsQuestUnobtainable", q.Id) && !Q("WigglyQuest.IsQuestLocked", q.Id));
                if (next.Id == null)
                {
                    var left = questQueue.Where(q => !Q("WigglyQuest.IsQuestComplete", q.Id) && !Q("WigglyQuest.IsQuestUnobtainable", q.Id)).ToList();
                    if (left.Count > 0) Say($"Квесты линии, которые не сделаны: {string.Join(", ", left.Select(q => $"{q.Name} ({q.Level})"))} — заблокированы или не дошли (beta).");
                    Go(Step.QuestStop, "");
                    return;
                }
                questTried.Add(next.Id);
                if (!Q("WigglyQuest.StartSingleQuest", next.Id))
                {
                    Say($"Questionable не взял квест «{next.Name}» — пропускаю.");
                    return;
                }
                currentQuest = next;
                Go(Step.Quests, $"Квест {p.Jobs.GetAny(jobId)?.Abbr} «{next.Name}» ({next.Level}) — делает Questionable.");
                return;
            }

            case Step.Quests:
                if (now - stepAt < TimeSpan.FromSeconds(5)) return;
                if (!GcFarm.AutoDutyStopped() && !InDuty)
                {
                    Say("Questionable сам запустил прокачку под MSQ — останавливаю. Выключи в нём «Run AutoDuty Leveling mode when underleveled for MSQ».");
                    QStop();
                    Cmd("/autoduty stop");
                    Go(Step.QuestStop, "");
                    return;
                }
                if (Q("WigglyQuest.IsQuestComplete", currentQuest.Id))
                {
                    QStop();
                    Go(Step.QuestNext, $"Квест «{currentQuest.Name}» сделан.");
                    return;
                }
                if (!QRunning() && Idle)
                {
                    idleSince ??= now;
                    if (now - idleSince < TimeSpan.FromSeconds(Math.Max(10, C.LevelQuestIdleSeconds))) return;
                    Go(Step.QuestNext, $"Questionable остановился, а квест «{currentQuest.Name}» не сделан — пропускаю (beta).");
                    return;
                }
                idleSince = null;
                if (now - stepAt < TimeSpan.FromMinutes(Math.Max(5, C.LevelQuestMaxMinutes))) return;
                QStop();
                Go(Step.QuestNext, $"Квест «{currentQuest.Name}» упёрся в лимит времени — пропускаю.");
                return;

            case Step.QuestStop:
                if (InDuty) { Now = "Жду конца данжа, который запустил Questionable…"; return; }
                if (now - stepAt < TimeSpan.FromSeconds(3) || Busy) return;
                Go(Step.Decide, "");
                return;

            case Step.Fates:
                Now = $"FATE через Auto FATE Grind: уровень {Level()} → {fateGoal}.";
                if (Level() >= fateGoal)
                {
                    Cmd("/afg stop soft");
                    Go(Step.FateStop, $"Достигнут {Level()} — прошу AFG закончить текущий FATE.");
                    return;
                }
                if (now - t0 > TimeSpan.FromMinutes(Math.Max(10, C.LevelFateMaxMinutes)))
                {
                    Cmd("/afg stop");
                    Stop("FATE-фаза упёрлась в лимит времени — стоп.");
                }
                return;

            case Step.FateStop:
                if (!InFate() && Idle)
                {
                    idleSince ??= now;
                    if (now - idleSince >= TimeSpan.FromSeconds(10)) Go(Step.Decide, "");
                }
                else idleSince = null;
                if (step == Step.FateStop && now - stepAt > TimeSpan.FromMinutes(15))
                {
                    Cmd("/afg stop");
                    Go(Step.Decide, "");
                }
                return;

            case Step.VariantCfg:
            {
                var duties = GcFarm.VariantDuties(Level(), out var why);
                // The dungeon chosen in the settings, otherwise the newest one AutoDuty allows at this level.
                var duty = duties.FirstOrDefault(d => d.Territory == C.LevelVariantTerritory);
                if (duty.Territory == 0) duty = duties.FirstOrDefault();
                if (duty.Territory == 0)
                {
                    variantFailLevel = Level();
                    Say($"Вариант-данж не запустить ({why}) — качаюсь в обычных данжах.");
                    EnterDungeon();
                    return;
                }
                variant = true;
                variantTerritory = duty.Territory;
                variantName = duty.Name;
                // "/autoduty run" ignores its arguments while AutoDuty's leveling mode is on.
                Cmd("/autoduty cfg leveling None");
                Go(Step.VariantRun, $"Уровень {Level()} — вариант-данж «{duty.Name}» через AutoDuty (Variant).");
                return;
            }

            case Step.VariantRun:
                if (now - stepAt < TimeSpan.FromSeconds(1)) return;
                Cmd($"/autoduty run Variant {variantTerritory} 1");
                t0 = now;
                Go(Step.DungeonEnter, "");
                return;

            case Step.DungeonCfg:
                Cmd($"/autoduty cfg leveling {modes[modeIndex]}");
                Go(Step.DungeonRun, $"Уровень {Level()} — данж через AutoDuty ({ModeText()}).");
                return;

            case Step.DungeonRun:
                if (now - stepAt < TimeSpan.FromSeconds(1)) return;
                Cmd("/autoduty run 1");
                t0 = now;
                Go(Step.DungeonEnter, "");
                return;

            case Step.DungeonEnter:
                if (now - stepAt < TimeSpan.FromSeconds(5)) return;
                if (InDuty)
                {
                    stallPos = null;
                    Go(Step.DungeonIn, "");
                    Now = $"AutoDuty проходит данж ({ModeText()}), уровень {Level()}.";
                    return;
                }
                // RegisterVariantDuty opens the VVD finder, picks the dungeon and confirms it, so give it longer.
                var giveUp = TimeSpan.FromSeconds(variant ? 60 : 20);
                if ((now - t0 > giveUp && GcFarm.AutoDutyStopped() && !Busy) || now - t0 > TimeSpan.FromMinutes(variant ? 5 : 3))
                {
                    if (!GcFarm.AutoDutyStopped()) Cmd("/autoduty stop");
                    NoEntry();
                }
                return;

            case Step.DungeonIn:
                if (InDuty || !GcFarm.AutoDutyStopped() || Busy)
                {
                    Now = $"AutoDuty проходит данж ({ModeText()}), уровень {Level()}.";
                    if (now - t0 > TimeSpan.FromMinutes(Math.Max(30, C.LevelDungeonMaxMinutes)))
                    {
                        Cmd("/autoduty stop");
                        Stop("Данж длится слишком долго — остановил AutoDuty и автоуровень.");
                        return;
                    }
                    if (Stalled(now))
                    {
                        Cmd("/autoduty stop");
                        Go(Step.DungeonLeave, $"Персонаж стоит на месте {C.LevelStallMinutes} мин — останавливаю AutoDuty и пробую заново.");
                    }
                    return;
                }
                if (now - stepAt < TimeSpan.FromSeconds(5)) return;
                Cmd("/autoduty autoequip");
                Go(Step.AfterEquip, "Данж пройден — надеваю лучшее.");
                return;

            case Step.DungeonLeave:
                // AutoDuty stopped inside a stuck duty: give it time to leave, then retry from the top.
                if ((InDuty || Busy) && now - stepAt < TimeSpan.FromMinutes(2)) return;
                if (InDuty) { Stop("Застрял в данже и не смог выйти — выйди вручную и перезапусти."); return; }
                Go(Step.Pause, "");
                afterPause = Step.Decide;
                return;

            case Step.AfterEquip:
                if (!HelperDone(now, 2, "AutoEquipHelper")) return;
                if (C.LevelGcFreeSlots > 0 && FreeSlots() < C.LevelGcFreeSlots)
                {
                    Cmd("/autoduty gcturnin");
                    Go(Step.AfterTurnIn, $"Свободно {FreeSlots()} слотов — сдаю лут в Grand Company.");
                    return;
                }
                Go(Step.Decide, "");
                return;

            case Step.AfterTurnIn:
                if (!HelperDone(now, 15, "GCTurninHelper")) return;
                Cmd("/autoduty autoequip");
                Go(Step.AfterEquip2, "");
                return;

            case Step.AfterEquip2:
                if (!HelperDone(now, 2, "AutoEquipHelper")) return;
                Go(Step.Decide, "");
                return;

            case Step.RetryEquip:
                if (!HelperDone(now, 2, "AutoEquipHelper")) return;
                Go(Step.DungeonCfg, "");
                return;
        }
    }

    private string ModeText() => variant ? "Variant" : modeIndex < modes.Count ? modes[modeIndex] : "Support";

    /// <summary>Regular leveling dungeons through AutoDuty's leveling mode (Support, or Trust from 71).</summary>
    private void EnterDungeon()
    {
        variant = false;
        modes = Level() >= 71 ? new() { C.LevelTrustMode, "Support" } : new() { "Support" };
        modeIndex = 0;
        attempt = 1;
        Go(Step.DungeonCfg, "");
    }

    private void NoEntry()
    {
        if (variant)
        {
            variantFailLevel = Level();
            variant = false;
            Say($"AutoDuty не смог запустить вариант-данж «{variantName}» — качаюсь в обычных данжах.");
            EnterDungeon();
            return;
        }
        Say($"AutoDuty не смог зайти в данж в режиме {modes[modeIndex]}.");
        modeIndex++;
        if (modeIndex < modes.Count) { Go(Step.DungeonCfg, ""); return; }
        if (attempt == 1)
        {
            attempt = 2;
            modeIndex = 0;
            Cmd("/autoduty autoequip");
            Go(Step.RetryEquip, "Никуда не пускает — надеваю рекомендуемый шмот и пробую снова.");
            return;
        }
        Stop($"Стоп: ни в один данж для {p.Jobs.GetAny(jobId)?.Abbr} {Level()} не пустило даже после смены шмота. Скорее всего, не хватает item level.");
    }
}
