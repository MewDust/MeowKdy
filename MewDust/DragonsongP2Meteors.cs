using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using KodakkuAssist.Module.Draw;
using KodakkuAssist.Module.GameEvent;
using KodakkuAssist.Script;

namespace MewDust.Dragonsong;

[ScriptType(name: "龙诗P2 陨石落点", territorys: [968, 1112, 179],
    guid: "a3128a0e-14aa-4128-ac2e-61a5ed2b365b", version: "0.0.3.7", author: "MewDust",
    note: "",
    updateInfo: "塔内预站位，按回放时序推进七颗陨石，确认末颗生成后提前回塔。")]
public class DragonsongP2Meteors : IDisposable
{
    private const string Prefix = "DSR_P2_Meteor_";
    private const string ManualPrefix = "DSR_P2_Mewys_";
    private const string GreenMovePrefix = "PromeRotation.GreenMove.";
    private const int ManualLifetime = 7200000;
    // Draw API requires a positive lifetime. Own seventh 25577 removes the
    // completed meteor route; round reset / unload removes remaining drawings.
    private const int RouteLifetime = int.MaxValue;
    private const string MewysHelp = "仅限忆罪宫（1112）、绝龙诗（968/地图758）或区域179/地图28、758。角度：120、150、180、210、240。/Mewys 120绘制陨石路线和终点塔；/Mewys move 120测试PR绿玩移动；/Mewys stop停止测试移动；/Mewys off清图并停止测试移动。";
    private static readonly (int First, int Second)[] KarlinMeteorPairs =
    [
        (0, 3), (4, 7), (0, 1), (4, 5), (0, 2), (4, 6),
        (1, 3), (5, 7), (2, 3), (6, 7), (1, 2), (5, 6),
    ];
    private static readonly Vector3 TestOffset = new(300, -54.97f, -500);
    private ICommandManager commands;
    private IClientState clientState;
    private IFramework movementFramework;
    private CommandInfo commandInfo;
    private ICallGateProvider<string, object> testIpc;
    private bool ownsTestIpc;
    private bool disposed;
    private const uint FireObject = 0x1EB686, IceObject = 0x1EB682;
    private readonly object gate = new();
    private readonly HashSet<ulong> prey = new();
    private readonly bool[] towerSlots = new bool[16];
    private readonly Vector3[] towerPositions = new Vector3[16];
    private readonly Dictionary<ulong, Vector3> actualStartTowers = new();
    private readonly HashSet<(ulong Target, ulong Source)> drops = new();
    private readonly HashSet<ulong> own25577Sources = new();
    private readonly Dictionary<ulong, int> completed = new();
    private ScriptAccessory accessory;
    private long generation;
    private bool active, planned, pending;
    private bool own29564Received;
    private ulong runOwner;
    private long towerHitTick;
    private int guideStage;
    private bool meteorMoveStarted, meteorMoveEnabled;
    private int submittedMeteorStage = -1;
    private int own25577Count;
    private Plan[] plans;
    private ulong[] runnerIds = Array.Empty<ulong>();
    private uint lastDrawViewpoint;
    private bool secondTowerMovePending;
    private Vector3[] secondTowerTargets = Array.Empty<Vector3>();
    private Hazard[] routeHazards = Array.Empty<Hazard>();
    private object greenMoveToPointSub, greenMoveClearQueueSub, greenMoveStopSub;
    private MethodInfo greenMoveToPointInvoke, greenMoveClearQueueInvoke, greenMoveStopInvoke;
    private object greenMoveAppendPointSub;
    private MethodInfo greenMoveAppendPointInvoke;
    private bool greenMoveActive, warnedGreenMove, greenMoveAborted, greenMoveTestActive;
    private bool manualDrawActive;
    private long greenMoveTestGeneration;
    private ulong greenMoveOwner;
    private uint greenMoveTerritory, greenMoveMap;
    private long nextMovementCheck;

    private float EffectiveGreenMoveTolerance => float.IsFinite(GreenMoveTolerance)
        && GreenMoveTolerance > 0f ? GreenMoveTolerance : 0.1f;

    [UserSetting("启用PR GreenMove自动移动")]
    public bool EnableGreenMove { get; set; } = false;

    [UserSetting("PR移动判定距离")]
    public float GreenMoveTolerance { get; set; } = 0.1f;

    [UserSetting("PR移动速度倍率")]
    public float GreenMoveSpeedMultiplier { get; set; } = 1.0f;

    private const float PlanningSpeed = 6f;
    private const float PartnerPlanningSpeed = 6f;

    [UserSetting("PR移动忽略Y轴")]
    public bool GreenMoveIgnoreY { get; set; } = true;

    [UserSetting("PR移动前清空队列")]
    public bool GreenMoveClearQueueBeforeMove { get; set; } = true;

    [UserSetting("PR移动最大读条等待ms")]
    public int GreenMoveMaxCastWaitMs { get; set; } = 2500;

    [UserSetting("PR移动等待队列读条/滑步")]
    public bool GreenMoveWaitForQueuedCast { get; set; } = true;

    public void Init(ScriptAccessory a)
    {
        lock (gate) { accessory = a; disposed = false; Reset(a); a.Method.RemoveDraw("^" + ManualPrefix); RegisterTestInputs(a); }
    }

    private void Reset(ScriptAccessory a)
    {
        generation++;
        greenMoveTestGeneration++;
        if (greenMoveActive) GreenMoveStopAndClear(a);
        greenMoveTestActive = false;
        manualDrawActive = false;
        greenMoveAborted = false;
        if (!greenMoveActive) warnedGreenMove = false;
        active = planned = pending = own29564Received = meteorMoveStarted = meteorMoveEnabled = false;
        towerHitTick = 0;
        runOwner = 0;
        guideStage = 0;
        submittedMeteorStage = -1;
        lastDrawViewpoint = 0;
        secondTowerMovePending = false;
        prey.Clear(); Array.Clear(towerSlots); Array.Clear(towerPositions); actualStartTowers.Clear(); drops.Clear(); own25577Sources.Clear(); own25577Count = 0; completed.Clear(); plans = null; runnerIds = Array.Empty<ulong>(); secondTowerTargets = Array.Empty<Vector3>(); routeHazards = Array.Empty<Hazard>();
        a.Method.RemoveDraw("^" + Prefix);
        // A wipe invalidates every preview and production drawing owned by this
        // script, including manual Mewys overlays.
        a.Method.RemoveDraw("^" + ManualPrefix);
    }

    [ScriptMethod(name: "圣杖开始/重置", eventType: EventTypeEnum.StartCasting,
        eventCondition: ["ActionId:25569"], userControl: false)]
    public void Begin(Event e, ScriptAccessory a)
    {
        lock (gate) { Reset(a); active = true; }
    }

    [ScriptMethod(name: "团灭后清除陨石绘制并停止PR移动", eventType: EventTypeEnum.Director,
        eventCondition: ["Command:40000005"], userControl: false)]
    public void OnPartyWipe(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            // Director.Wipe is the authoritative duty-wide reset. Reset bumps
            // the generation, cancels delayed meteor callbacks, removes every
            // drawing owned by this script, and stops/clears an active GreenMove
            // queue before the next pull.
            Reset(a);
        }
    }

    // The script API has no slash-command registration helper. Resolve the host's
    // existing Dalamud services; never create a second command manager or plugin.
    private void RegisterTestInputs(ScriptAccessory a)
    {
        UnregisterTestInputs();
        try
        {
            var service = typeof(ScriptAccessory).Assembly.GetType("KodakkuAssist.Data.Service");
            commands = service?.GetProperty("Commands", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as ICommandManager;
            clientState = service?.GetProperty("ClientState", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as IClientState;
            if (clientState != null) clientState.TerritoryChanged += OnTestTerritoryChanged;
            movementFramework = service?.GetProperty("Framework", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as IFramework;
            if (movementFramework != null) movementFramework.Update += CheckGreenMoveOwner;
            commandInfo = new CommandInfo((command, args) => RunMewys(args))
            {
                HelpMessage = MewysHelp,
                ShowInHelp = true,
            };
            if (commands == null || !commands.AddHandler("/Mewys", commandInfo))
            {
                commandInfo = null;
                a.Log.Error("/Mewys注册失败，命令可能已被占用。仍可用 /e Mewys 120 测试。");
            }
            var plugin = service?.GetProperty("PluginInterface", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as IDalamudPluginInterface;
            if (plugin != null)
            {
                testIpc = plugin.GetIpcProvider<string, object>("MewDust.DSR.Mewys");
                testIpc.RegisterAction(RunMewys);
                ownsTestIpc = true;
            }
        }
        catch (Exception ex) { a.Log.Error("Mewys测试入口注册失败：" + ex.Message); }
    }

    private void UnregisterTestInputs()
    {
        if (commandInfo != null && commands != null
            && commands.Commands.TryGetValue("/Mewys", out var current) && ReferenceEquals(current, commandInfo))
            commands.RemoveHandler("/Mewys");
        commandInfo = null;
        commands = null;
        if (clientState != null) clientState.TerritoryChanged -= OnTestTerritoryChanged;
        clientState = null;
        if (movementFramework != null) movementFramework.Update -= CheckGreenMoveOwner;
        movementFramework = null;
        if (ownsTestIpc) testIpc?.UnregisterAction();
        ownsTestIpc = false;
        testIpc = null;
    }

    public static bool IsMewysTerritory(uint territory) => territory is 968 or 1112 or 179;

    public static bool IsMewysLocation(uint territory, uint map) =>
        territory == 1112 || territory == 968 && map == 758 || territory == 179 && (map == 28 || map == 758);

    public static Vector3 MewysSceneOffset(uint territory, uint map = 0) => territory == 1112 && map != 758
        ? TestOffset
        : Vector3.Zero;

    private void OnTestTerritoryChanged(uint territory)
    {
        lock (gate)
        {
            if (greenMoveTestActive && accessory != null) StopMewysGreenMove(accessory);
            if (active && accessory != null) Reset(accessory);
            if (accessory != null && greenMoveActive)
            {
                greenMoveAborted = true;
                GreenMoveStopAndClear(accessory);
            }
            // Even another allowed scene has different coordinates. Never carry
            // an old test route into it.
            accessory?.Method.RemoveDraw("^" + ManualPrefix);
            manualDrawActive = false;
        }
    }

    private void CheckGreenMoveOwner(IFramework framework)
    {
        lock (gate)
        {
            if (accessory == null) return;
            var player = accessory.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == accessory.Data.Me);
            if (player?.IsDead == true)
            {
                // Death is the reliable local wipe signal available to the
                // script. Reset also stops GreenMove and clears its queue.
                if (active || planned || greenMoveActive || greenMoveTestActive
                    || secondTowerMovePending || manualDrawActive || own25577Count > 0)
                    Reset(accessory);
                return;
            }
            RefreshProductionViewpointDraws(accessory);
            if (!greenMoveActive) return;
            long now = Environment.TickCount64;
            if (now < nextMovementCheck) return;
            nextMovementCheck = now + 100;
            var movingPlayer = accessory.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == greenMoveOwner);
            bool sceneChanged = clientState != null
                && (clientState.TerritoryType != greenMoveTerritory || clientState.MapId != greenMoveMap);
            if (!disposed && EnableGreenMove && !greenMoveAborted && !sceneChanged
                && accessory.Data.Me == greenMoveOwner && movingPlayer != null && !movingPlayer.IsDead) return;
            greenMoveAborted = true;
            if (greenMoveTestActive) StopMewysGreenMove(accessory);
            else GreenMoveStopAndClear(accessory);
        }
    }

    private void RefreshProductionViewpointDraws(ScriptAccessory a)
    {
        if (!planned || runnerIds.Length != 2 || plans == null || plans.Length != 2) return;
        uint viewpoint = a.Data.Me;
        if (viewpoint == lastDrawViewpoint) return;

        // Remove both cached views before drawing the current replay viewpoint.
        // Merely setting the other route's scale to zero leaves its old ImGui
        // geometry resident when the replay owner changes.
        foreach (var runnerId in runnerIds)
            a.Method.RemoveDraw($"^{Prefix}{runnerId:X}_");

        lastDrawViewpoint = viewpoint;
        int runner = Array.IndexOf(runnerIds, (ulong)viewpoint);
        if (runner < 0 || runner >= plans.Length || completed.GetValueOrDefault(viewpoint) >= 7) return;
        Draw(a, (ulong)viewpoint, plans[runner], runner, routeHazards);
    }

    [ScriptMethod(name: "本地测试 /e Mewys 角度", eventType: EventTypeEnum.Chat,
        eventCondition: ["Type:Echo"], userControl: false)]
    public void MewysEcho(Event e, ScriptAccessory a)
    {
        string text = (e["Message"] ?? string.Empty).Trim().TrimStart('/');
        var parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].Equals("Mewys", StringComparison.OrdinalIgnoreCase)) return;
        RunMewys(string.Join(" ", parts.Skip(1)));
    }

    public static bool TryParseMewys(string input, out int degrees, out bool off)
    {
        degrees = 0;
        string arg = (input ?? string.Empty).Trim();
        off = arg.Equals("off", StringComparison.OrdinalIgnoreCase);
        if (off) return true;
        if (!int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out degrees)) return false;
        return degrees is 120 or 150 or 180 or 210 or 240;
    }

    private void RunMewys(string input)
    {
        lock (gate)
        {
            if (disposed || accessory == null) return;
            var args = (input ?? string.Empty).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 1 && args[0].Equals("stop", StringComparison.OrdinalIgnoreCase))
            {
                StopMewysGreenMove(accessory);
                return;
            }
            bool moveTest = args.Length > 0 && args[0].Equals("move", StringComparison.OrdinalIgnoreCase);
            if (moveTest) input = args.Length == 2 ? args[1] : string.Empty;
            if (!TryParseMewys(input, out int degrees, out bool off))
            {
                accessory.Log.Error(MewysHelp);
                return;
            }
            if (off && !moveTest)
            {
                accessory.Method.RemoveDraw("^" + ManualPrefix);
                manualDrawActive = false;
                if (greenMoveTestActive) StopMewysGreenMove(accessory);
                return;
            }
            if (off) { accessory.Log.Error(MewysHelp); return; }
            if (!IsMewysLocation(clientState?.TerritoryType ?? 0, clientState?.MapId ?? 0))
            {
                accessory.Log.Error("Mewys测试仅限忆罪宫（1112）、绝龙诗（968/地图758）或区域179/地图28、758。");
                return;
            }
            if (moveTest)
            {
                StartMewysGreenMoveTest(accessory, degrees);
                return;
            }
            if (greenMoveTestActive) StopMewysGreenMove(accessory);
            accessory.Method.RemoveDraw("^" + ManualPrefix);
            manualDrawActive = false;
            DrawManualMewys(accessory, degrees);
        }
    }

    private void StartMewysGreenMoveTest(ScriptAccessory a, int degrees)
    {
        if (!EnableGreenMove)
        {
            a.Log.Error("PR绿玩移动测试未启动：请先启用“启用PR GreenMove自动移动”。");
            return;
        }
        if (greenMoveTestActive) StopMewysGreenMove(a);
        if (active || planned || greenMoveActive)
        {
            a.Log.Error("PR绿玩移动测试未启动：当前已有陨石移动任务，请先完成或停止当前任务。");
            return;
        }

        ulong me = a.Data.Me;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == me);
        if (player == null)
        {
            a.Log.Error("PR绿玩移动测试未启动：无法读取当前玩家坐标。");
            return;
        }

        accessory.Method.RemoveDraw("^" + ManualPrefix);
        var offset = MewysSceneOffset(clientState?.TerritoryType ?? 0, clientState?.MapId ?? 0);
        var local = player.Position - offset;
        var hazards = CreateTestHazards(degrees);
        if (player.IsDead || !Safe(local, hazards))
        {
            a.Log.Error("PR绿玩移动测试未启动：请存活并站在模拟场地的冰火外侧安全走廊。");
            return;
        }
        if (!TryPlanMewysPair(degrees, hazards, out var pair,
                out var moveTestTowers, out var moveTestTargets, out var samplePair, out bool reference))
        {
            a.Log.Error("PR绿玩移动测试未启动：所有Karlin示例塔位都无法满足陨石间距、危险区、移动速度或回塔时间。");
            return;
        }
        if (!HasMewysComplementaryAngles(pair, degrees))
        {
            a.Log.Error($"PR绿玩移动测试未启动：测试路线角度不匹配，期望{degrees}°和{360 - degrees}°。");
            return;
        }

        if (!TryOpeningRoute(local, pair[0].Points[0], hazards, out var opening))
        {
            a.Log.Error("PR绿玩移动测试未启动：当前站位到起点没有安全路径。");
            return;
        }

        for (int i = 0; i < hazards.Length; i++)
        {
            var dp = a.Data.GetDefaultDrawProperties();
            dp.Name = $"{ManualPrefix}MoveTest_Hazard_{i}";
            dp.Position = hazards[i].Center + offset;
            dp.Scale = new Vector2(hazards[i].Radius);
            dp.Color = i % 2 == 0 ? new Vector4(0.25f, 0.55f, 1, 0.35f) : new Vector4(1, 0.25f, 0.1f, 0.35f);
            dp.DestoryAt = ManualLifetime;
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Circle, dp);
        }
        for (int runner = 0; runner < moveTestTowers.Length; runner++)
            DrawManualTower(a, moveTestTowers[runner], runner,
                ManualPrefix + $"MoveTest_StartTower_{runner}", ManualLifetime, offset);
        for (int runner = 0; runner < pair.Length; runner++)
            Draw(a, 0, pair[runner], runner, hazards, ManualPrefix + $"MoveTest_Runner{runner}_", ManualLifetime, true, offset);
        for (int runner = 0; runner < pair.Length; runner++)
            DrawManualTerminal(a, pair[runner], secondTower: moveTestTargets[runner],
                runner, hazards, ManualPrefix + $"MoveTest_", ManualLifetime, offset);
        manualDrawActive = true;

        // Test movement has a separate token; Begin/Reset/stop invalidates every pending check.
        greenMoveTestActive = true;
        long token = ++greenMoveTestGeneration;
        greenMoveAborted = false;
        warnedGreenMove = false;
        for (int i = 0; i < opening.Length; i++)
        {
            if (!GreenMoveToPoint(opening[i] + offset, a, i == 0 && GreenMoveClearQueueBeforeMove))
            {
                StopMewysGreenMove(a);
                return;
            }
        }
        a.Method.RunDelayed(100, () => PollMewysGreenMove(a, pair[0], hazards, offset, me, token, 0, 0));
        a.Method.SendChat($"/e PR测试移动已启动（{(reference ? "参考路线" : "严格路线")}），Karlin点名{samplePair.First}/{samplePair.Second}，青色{pair[0].Degrees:F0}°、橙色{pair[1].Degrees:F0}°。/Mewys stop可立即停止。");
    }

    private void PollMewysGreenMove(ScriptAccessory a, Plan plan, Hazard[] hazards, Vector3 offset,
        ulong playerId, long token, int targetIndex, int checks)
    {
        lock (gate)
        {
            if (disposed || !greenMoveTestActive || token != greenMoveTestGeneration) return;
            var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == playerId);
            if (!EnableGreenMove || greenMoveAborted || a.Data.Me != playerId || player == null || player.IsDead
                || !IsMewysLocation(clientState?.TerritoryType ?? 0, clientState?.MapId ?? 0))
            {
                StopMewysGreenMove(a);
                return;
            }
            var destination = plan.Points[targetIndex] + offset;
            float arrivalDistance = GreenMoveIgnoreY ? Distance(player.Position, destination) : Vector3.Distance(player.Position, destination);
            if (arrivalDistance > EffectiveGreenMoveTolerance)
            {
                if (checks >= 100)
                {
                    a.Method.SendChat("/e PR测试移动到点超时，已停止并清队列。");
                    StopMewysGreenMove(a);
                }
                else a.Method.RunDelayed(100, () => PollMewysGreenMove(a, plan, hazards, offset, playerId, token, targetIndex, checks + 1));
                return;
            }
            if (targetIndex == 6)
            {
                StopMewysGreenMove(a, removeDraw: false);
                a.Method.SendChat("/e PR七点测试移动完成；/Mewys off清图。");
                return;
            }
            if (!GreenMoveAlongPlannedLeg(a, plan, targetIndex, targetIndex + 1, hazards, offset))
            {
                a.Method.SendChat("/e PR测试折线提交失败，已停止并清队列。");
                StopMewysGreenMove(a);
                return;
            }
            // Simulate one drop interval, then wait for arrival before advancing.
            a.Method.RunDelayed(1450, () => PollMewysGreenMove(a, plan, hazards, offset, playerId, token, targetIndex + 1, 0));
        }
    }

    private void StopMewysGreenMove(ScriptAccessory a, bool removeDraw = true)
    {
        if (!greenMoveTestActive) return;
        greenMoveTestGeneration++;
        if (greenMoveTestActive) GreenMoveStopAndClear(a, force: true);
        greenMoveTestActive = false;
        if (removeDraw) a.Method.RemoveDraw("^" + ManualPrefix + "MoveTest_");
        if (removeDraw) manualDrawActive = false;
    }

    // Fixed arena coordinates permit inspection without a party, prey or combat.
    // Both manual commands use the same real-speed strict/reference selection.
    // Select a valid pair of outer tower slots around opposite Karlin quadrants.
    private static Vector3[] TestStartTowers(int degrees)
    {
        int opening = Math.Clamp(180 - degrees, -30, 30);
        return [Point(18f, opening * MathF.PI / 180), Point(18f, (opening + degrees) * MathF.PI / 180)];
    }

    public static Hazard[] CreateTestHazards() => CreateTestHazards(180);
    public static Hazard[] CreateTestHazards(int degrees)
    {
        var starts = TestStartTowers(degrees);
        return Enumerable.Range(0, 8).Select(i =>
        {
            float angle = i * MathF.PI / 4;
            var center = Point(i % 2 == 0 ? 10.5f : 13.2f, angle);
            if (starts.Any(t => Distance(t, center) < 7f + Margin)) center = Point(11.5f, angle);
            return new Hazard(center, 7f);
        }).ToArray();
    }

    private bool TryPlanMewysPair(int degrees, Hazard[] hazards,
        out Plan[] pair, out Vector3[] startTowers, out Vector3[] terminalTowers,
        out (int First, int Second) samplePair, out bool reference)
    {
        pair = Array.Empty<Plan>();
        startTowers = Array.Empty<Vector3>();
        terminalTowers = Array.Empty<Vector3>();
        samplePair = (-1, -1);
        reference = false;
        if (degrees is not (120 or 150 or 180 or 210 or 240)) return false;

        startTowers = TestStartTowers(degrees);
        var examples = new List<((int First, int Second) Indices, Vector3[] Targets)>();
        foreach (var indices in KarlinMeteorPairs)
        {
            if (!TryGetKarlinMeteorTeam(indices.First, indices.Second, out var team)) continue;
            var targets = new[]
            {
                KarlinSecondTower(team, indices.Second),
                KarlinSecondTower(team, indices.First),
            };
            if (Distance(targets[0], SecondTowerForStart(startTowers[0])) > 0.01f
                || Distance(targets[1], SecondTowerForStart(startTowers[1])) > 0.01f
                || examples.Any(x => x.Targets.SequenceEqual(targets))) continue;
            examples.Add((indices, targets));
            if (!TryPlanPairForConfiguredSpeeds(startTowers, hazards, out var candidate,
                    null, 0, targets)
                || !HasMewysComplementaryAngles(candidate, degrees)) continue;
            pair = candidate;
            terminalTowers = targets;
            samplePair = indices;
            return true;
        }

        reference = true;
        double best = double.PositiveInfinity;
        foreach (var (indices, targets) in examples)
        {
            var candidate = BuildBestReferencePair(startTowers, hazards, EffectiveOwnPlanningSpeed(),
                PartnerPlanningSpeed, targets, out var score);
            if (score >= best || !HasMewysComplementaryAngles(candidate, degrees)) continue;
            best = score;
            pair = candidate;
            terminalTowers = targets;
            samplePair = indices;
        }
        return pair.Length == 2;
    }

    private static bool HasMewysComplementaryAngles(Plan[] pair, int degrees) =>
        pair?.Length == 2
        && MathF.Abs(pair[0].Degrees - degrees) < 0.1f
        && MathF.Abs(pair[1].Degrees - (360 - degrees)) < 0.1f;

    private void DrawManualMewys(ScriptAccessory a, int degrees)
    {
        var hazards = CreateTestHazards(degrees);
        var sceneOffset = MewysSceneOffset(clientState?.TerritoryType ?? 0, clientState?.MapId ?? 0);
        if (!TryPlanMewysPair(degrees, hazards, out var pair,
                out var towers, out var terminalTowers, out var samplePair, out bool reference))
        {
            a.Log.Error("Mewys测试规划失败：所有Karlin示例塔位都无法满足陨石间距、危险区、移动速度或回塔时间。");
            return;
        }
        for (int i = 0; i < hazards.Length; i++)
        {
            var dp = a.Data.GetDefaultDrawProperties();
            dp.Name = $"{ManualPrefix}Hazard_{i}";
            dp.Position = hazards[i].Center + sceneOffset;
            dp.Scale = new Vector2(hazards[i].Radius);
            dp.Color = i % 2 == 0 ? new Vector4(0.25f, 0.55f, 1, 0.35f) : new Vector4(1, 0.25f, 0.1f, 0.35f);
            dp.DestoryAt = ManualLifetime;
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Circle, dp);
        }
        for (int runner = 0; runner < 2; runner++)
        {
            var tower = a.Data.GetDefaultDrawProperties();
            tower.Name = $"{ManualPrefix}Tower_{runner}";
            tower.Position = towers[runner] + sceneOffset;
            tower.Scale = new Vector2(3f);
            tower.InnerScale = new Vector2(2.9f);
            tower.Radian = MathF.Tau;
            tower.Color = ManualRunnerColor(runner);
            tower.DestoryAt = ManualLifetime;
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Donut, tower);
            // Reuse production drawing and pair planning; force both test runners visible.
            Draw(a, 0, pair[runner], runner, hazards, ManualPrefix + $"Runner{runner}_", ManualLifetime, true, sceneOffset);
            DrawManualTerminal(a, pair[runner], terminalTowers[runner], runner,
                hazards, ManualPrefix, ManualLifetime, sceneOffset);
        }
        string speedNote = $"，{(reference ? "参考路线" : "严格路线")}，本人规划速度{EffectiveOwnPlanningSpeed():F2}米/秒";
        a.Log.Debug($"Mewys：Karlin点名{samplePair.First}/{samplePair.Second}示例，青色{pair[0].Degrees:F0}°、橙色{pair[1].Degrees:F0}°{speedNote}；模拟冰火区8个、起跑塔2个、终点塔2个和陨石点14个；/Mewys off取消。");
        manualDrawActive = true;
    }

    private void DrawManualTerminal(ScriptAccessory a, Plan plan, Vector3 secondTower, int runner,
        Hazard[] hazards, string drawPrefix, int lifetime, Vector3 sceneOffset)
    {
        var color = ManualRunnerColor(runner);
        DrawManualTower(a, secondTower, runner,
            drawPrefix + $"EndTower_{runner}", lifetime, sceneOffset);

        if (!TryTowerRoute(plan.Points[6], secondTower, hazards,
                (runner == 0 ? EffectiveOwnPlanningSpeed() : PartnerPlanningSpeed) * TowerTransferWindowSeconds, out var route))
        {
            a.Log.Debug($"Mewys：{(runner == 0 ? "青色" : "橙色")}终点塔圈已绘制，当前模拟危险区下没有安全转塔折线。");
            return;
        }

        var previous = plan.Points[6];
        for (int i = 0; i < route.Length; i++)
        {
            var line = a.Data.GetDefaultDrawProperties();
            line.Name = $"{drawPrefix}EndTowerPath_{runner}_{i}";
            line.Position = previous + sceneOffset;
            line.TargetPosition = route[i] + sceneOffset;
            line.Scale = new Vector2(0.35f);
            line.ScaleMode = ScaleMode.YByDistance;
            line.Color = color;
            line.DestoryAt = lifetime;
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Line, line);
            previous = route[i];
        }
    }

    private static Vector4 ManualRunnerColor(int runner) => runner == 0
        ? new Vector4(0, 1, 1, 0.45f)
        : new Vector4(1, 0.65f, 0, 0.45f);

    private static void DrawManualTower(ScriptAccessory a, Vector3 position, int runner,
        string name, int lifetime, Vector3 sceneOffset)
    {
        var tower = a.Data.GetDefaultDrawProperties();
        tower.Name = name;
        tower.Position = position + sceneOffset;
        tower.Scale = new Vector2(3f);
        tower.InnerScale = new Vector2(2.9f);
        tower.Radian = MathF.Tau;
        tower.Color = ManualRunnerColor(runner);
        tower.DestoryAt = lifetime;
        a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Donut, tower);
    }

    // 猎物562不依赖实例头标偏移。参考P2文件中的-45是相对首个头标，不能直接当绝对ID。
    [ScriptMethod(name: "陨石点名采集", eventType: EventTypeEnum.StatusAdd,
        eventCondition: ["StatusID:562"], userControl: false)]
    public void OnPrey(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            if (!active || planned || !a.Data.PartyList.Any(id => id == e.TargetId)) return;
            prey.Add(e.TargetId);
        }
    }

    [ScriptMethod(name: "第一轮塔位置采集", eventType: EventTypeEnum.StartCasting,
        eventCondition: ["ActionId:29564"], userControl: false)]
    public void OnTower(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            if (!active || planned) return;
            int slot = TowerSlot(e.SourcePosition);
            if (slot < 0) return;
            towerSlots[slot] = true;
            towerPositions[slot] = e.SourcePosition;
        }
    }

    [ScriptMethod(name: "陨石起跑塔预定位", eventType: EventTypeEnum.StartCasting,
        eventCondition: ["ActionId:25576"], userControl: false)]
    public void PrepareOpening(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            if (!active) return;
            var g = generation;
            // 七秒冰火结算后玩家进入塔；在约十二秒首颗快照之前预画塔内首颗目标。
            a.Method.RunDelayed(10000, () => CaptureOpening(a, g, 0));
        }
    }

    private void CaptureOpening(ScriptAccessory a, long g, int retry)
    {
        lock (gate)
        {
            if (g != generation || !active || planned || own29564Received || actualStartTowers.Count != 0) return;
            bool ready = prey.Count == 2 && towerSlots.Count(x => x) == 8;
            var captured = new Dictionary<ulong, Vector3>();
            if (ready)
            {
                var objects = a.Data.Objects.ToArray();
                foreach (var id in prey)
                {
                    var player = objects.FirstOrDefault(o => o != null && o.GameObjectId == id);
                    if (player == null) { ready = false; break; }
                    var nearby = Enumerable.Range(0, 12).Where(i => towerSlots[i]
                        && Distance(player.Position, towerPositions[i]) <= 3f).ToArray();
                    if (nearby.Length != 1) { ready = false; break; }
                    captured[id] = towerPositions[nearby[0]];
                }
                ready &= captured.Count == 2 && captured.Values.Distinct().Count() == 2;
            }
            if (ready)
            {
                // A late hazard object must not permanently consume the preposition attempt.
                var zones = a.Data.Objects.Where(o => o != null && o.DataId is FireObject or IceObject).ToArray();
                ready = zones.Length == 8 && zones.Count(o => o.DataId == FireObject) == 4;
            }
            if (ready)
            {
                actualStartTowers.Clear();
                foreach (var item in captured) actualStartTowers[item.Key] = item.Value;
                Build(a, g);
                // A complete opening snapshot was evaluated. Retrying a failed
                // geometric plan cannot change the locked towers and repeated
                // runs used to spam the same warning without drawing anything.
                return;
            }
            if (!planned && retry < 18 && !own29564Received)
                a.Method.RunDelayed(100, () => CaptureOpening(a, g, retry + 1));
        }
    }

    [ScriptMethod(name: "锁定两名陨石玩家实际起跑塔", eventType: EventTypeEnum.ActionEffect,
        eventCondition: ["ActionId:29564"], userControl: false)]
    public void OnTowerResolved(Event e, ScriptAccessory a)
    {
        long received = Environment.TickCount64;
        lock (gate)
        {
            if (!active || !prey.Contains(e.TargetId)) return;
            if (e.TargetId == a.Data.Me && !own29564Received && (runOwner == 0 || runOwner == e.TargetId))
            {
                runOwner = e.TargetId;
                towerHitTick = received;
                own29564Received = true;
                TryStartProductionGreenMove(a);
            }
            if (planned) return;
            int slot = TowerSlot(e.SourcePosition);
            if (slot < 0 || !towerSlots[slot])
            {
                a.Log.Error("陨石路线等待：踩塔结算位置未匹配到本轮已记录的塔位。");
                return;
            }
            actualStartTowers[e.TargetId] = towerPositions[slot];
            if (prey.Count != 2 || actualStartTowers.Count != 2 || pending) return;
            pending = true;
            // 捕获实际踩下的塔，支持队员主动调整塔位；不把推荐分配当作实际站位。
            var g = generation;
            Build(a, g);
        }
    }

    private void Build(ScriptAccessory a, long g, int retries = 6)
    {
        lock (gate)
        {
            if (g != generation || !active || planned) return;
            var ids = prey.OrderBy(id => a.Data.PartyList.FindIndex(p => p == id)).ToArray();
            var objects = a.Data.Objects.ToArray();
            var players = ids.Select(id => objects.FirstOrDefault(o => o != null && o.GameObjectId == id)).ToArray();
            var fire = objects.Where(o => o != null && o.DataId == FireObject).Select(o => o.Position).ToArray();
            var ice = objects.Where(o => o != null && o.DataId == IceObject).Select(o => o.Position).ToArray();
            if (players.Any(p => p == null) || fire.Length != 4 || ice.Length != 4)
            {
                if (retries > 0)
                {
                    a.Method.RunDelayed(50, () => Build(a, g, retries - 1));
                    return;
                }
                a.Log.Error($"陨石路线未绘制：需要2名玩家、4火区、4冰区，当前火{fire.Length}/冰{ice.Length}。");
                return;
            }
            var hazards = fire.Concat(ice).Select(p => new Hazard(p, 7f)).ToArray();
            var startTowers = ids.Select(id => actualStartTowers[id]).ToArray();
            var partyIndices = ids.Select(id => a.Data.PartyList.FindIndex(member => member == id)).ToArray();
            if (partyIndices.Any(index => index < 0)
                || !TryGetKarlinMeteorTeam(partyIndices[0], partyIndices[1], out var plannedTeam))
            {
                a.Log.Error("陨石路线未绘制：Karlin脚本没有覆盖当前点名组合，不能猜测起点或终点塔。");
                return;
            }
            Vector3[] plannedTowers =
            [
                KarlinSecondTower(plannedTeam, partyIndices[1]),
                KarlinSecondTower(plannedTeam, partyIndices[0]),
            ];
            int ownRunner = Array.IndexOf(ids, a.Data.Me);
            bool strictPlan = TryPlanPairForConfiguredSpeeds(
                startTowers, hazards, out var pair, null, ownRunner, plannedTowers);
            if (!strictPlan)
            {
                pair = BuildBestReferencePair(startTowers, hazards,
                    ownRunner == 1 ? NormalizePlanningSpeed(PartnerPlanningSpeed) : EffectiveOwnPlanningSpeed(),
                    ownRunner == 1 ? EffectiveOwnPlanningSpeed() : NormalizePlanningSpeed(PartnerPlanningSpeed),
                    plannedTowers, out _);
                if (pair == null)
                {
                    a.Log.Error("陨石路线未绘制：无法构造参考点，请检查起跑塔坐标是否有效。");
                    return;
                }
                a.Log.Debug("严格双人规划未通过，已选用同一组参考点绘制和移动，实际移动仍逐段检查冰火和场界。");
            }
            plans = pair;
            runnerIds = ids;
            routeHazards = hazards;
            secondTowerTargets = plannedTowers;
            planned = true;
            lastDrawViewpoint = a.Data.Me;
            for (int runner = 0; runner < 2; runner++)
            {
                var id = ids[runner];
                completed[id] = 0;
                if (id == a.Data.Me)
                    Draw(a, id, pair[runner], runner, hazards);
                float from = Wrap(Angle(startTowers[runner])) * 180 / MathF.PI;
                float to = Wrap(Angle(startTowers[1 - runner])) * 180 / MathF.PI;
                string shape = pair[runner].Degrees < 180 ? "冰火外侧绕行" : "圆弧";
                a.Log.Debug($"陨石玩家{id:X}，起跑塔{from:F1}°→对方起跑塔{to:F1}°，顺时针{pair[runner].Degrees:F0}°档，{shape}，实际放石范围{Wrap(Angle(pair[runner].Points[6]) - Angle(pair[runner].Points[0])) * 180 / MathF.PI:F1}°，末点距Karlin塔心{Distance(pair[runner].Points[6], plannedTowers[runner]):F2}米。");
            }
            var allPoints = pair.SelectMany(p => p.Points).ToArray();
            bool closeComets = Enumerable.Range(0, allPoints.Length).Any(i =>
                Enumerable.Range(0, i).Any(j => Distance(allPoints[i], allPoints[j]) < MeteorMinimumSeparation));
            float ownSpeed = NormalizePlanningSpeed(PlanningSpeed);
            if (EnableGreenMove && float.IsFinite(GreenMoveSpeedMultiplier) && GreenMoveSpeedMultiplier > 0)
                ownSpeed *= Math.Clamp(GreenMoveSpeedMultiplier, 0.5f, 1.5f);
            float partnerSpeed = NormalizePlanningSpeed(PartnerPlanningSpeed);
            int speedOwner = ownRunner == 1 ? 1 : 0;
            bool cadenceUnsafe = !CadenceFits(pair[0], speedOwner == 0 ? ownSpeed : partnerSpeed)
                || !CadenceFits(pair[1], speedOwner == 1 ? ownSpeed : partnerSpeed);
            bool hazardOverlap = pair.SelectMany(p => p.Points).Any(p => !Safe(p, hazards));
            if (!strictPlan)
            {
                float terminal0 = Distance(pair[0].Points[6], plannedTowers[0]);
                float terminal1 = Distance(pair[1].Points[6], plannedTowers[1]);
                a.Log.Error($"陨石参考路线，末点距终点塔 {terminal0:F1}/{terminal1:F1} 米。"
                    + (closeComets ? "点距不足6米。" : "") + (cadenceUnsafe ? "存在超出移动预算的路段。" : "")
                    + (hazardOverlap ? "落点进入危险区。" : "")
                    + (EnableGreenMove ? "PR将按参考点移动，请留意实际落石和进塔时间。" : "PR开关已关闭。"));
            }
            // Preposition stays inside the opening tower. Only own 29564 starts the clock.
            TryStartOpeningPreposition(a);
            TryStartProductionGreenMove(a);
        }
    }

    private void TryStartOpeningPreposition(ScriptAccessory a)
    {
        if (!EnableGreenMove || own29564Received || greenMoveActive || greenMoveAborted || !planned) return;
        ulong me = a.Data.Me;
        int runner = Array.IndexOf(runnerIds, me);
        if (runner < 0 || !actualStartTowers.TryGetValue(me, out var tower)) return;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == me);
        if (player == null || player.IsDead ||
            !TryInsideTower(player.Position, plans[runner].Points[0], tower, routeHazards, out var route)) return;
        runOwner = me;
        QueueStageRoute(a, route, 0);
    }

    // A convex tower contains every chord between its inside points. Do not
    // use a general arena detour before the opening tower has resolved.
    private static bool TryInsideTower(Vector3 start, Vector3 end, Vector3 tower, Hazard[] hazards, out Vector3[] route)
    {
        route = Array.Empty<Vector3>();
        if (Distance(start, tower) > 3f || Distance(end, tower) > 2.9f || !Safe(end, hazards)) return false;
        bool CanLeave(Vector3 to)
        {
            // Several ARR starts are outside the 7 m hitbox but inside the
            // planning margin. Only move away from every such circle.
            if (Distance(start, new(100, 0, 100)) > Boundary || !Safe(to, hazards)) return false;
            var delta = to - start;
            delta.Y = 0;
            foreach (var h in hazards)
            {
                var from = start - h.Center;
                from.Y = 0;
                float along = Vector3.Dot(from, delta);
                if (from.Length() < h.Radius + Margin)
                {
                    if (from.Length() < h.Radius || along < 0) return false;
                }
                else if ((from + delta * Math.Clamp(-along / Math.Max(1e-6f, delta.LengthSquared()), 0f, 1f)).Length()
                         < h.Radius + Margin) return false;
            }
            return true;
        }
        if (CanLeave(end)) { route = [end]; return true; }
        float best = float.MaxValue;
        for (int n = 1; n <= 5; n++)
            for (int i = 0; i < 48; i++)
            {
                float angle = i * MathF.Tau / 48;
                var via = tower + new Vector3(MathF.Sin(angle), 0, -MathF.Cos(angle)) * (0.56f * n);
                float distance = Distance(start, via) + Distance(via, end);
                if (distance >= best || !CanLeave(via) || !SegmentSafe(via, end, hazards)) continue;
                best = distance;
                route = [via, end];
            }
        return route.Length > 0;
    }

    private void TryStartProductionGreenMove(ScriptAccessory a)
    {
        if (!own29564Received || !planned || own25577Count != 0 || meteorMoveStarted
            || greenMoveAborted || runOwner != a.Data.Me) return;
        int runner = Array.IndexOf(runnerIds, runOwner);
        if (runner < 0) return;
        meteorMoveStarted = true;
        meteorMoveEnabled = EnableGreenMove;
        if (EnableGreenMove && submittedMeteorStage < 0)
            SubmitMeteorStage(a, runOwner, generation, 0);
        ScheduleLeg(a, runOwner, generation, plans[runner], 1);
    }

    // Use planned polyline length, including bends, to choose the handoff time.
    private static int DepartureMs(Plan plan, int leg, float speed)
    {
        float length = 0;
        for (int i = plan.PointIndices[leg - 1]; i < plan.PointIndices[leg]; i++)
            length += Distance(plan.Path[i], plan.Path[i + 1]);
        int spare = MeteorPeriodMs - (int)MathF.Ceiling(1000 * length / NormalizePlanningSpeed(speed));
        // Split tight-leg travel over the sample instead of pausing at
        // an unreachable deadline. Leave most slack for dispatch jitter.
        int hold = Math.Clamp((spare - NetworkReserveMs) / 2, -75, 35);
        return FirstSnapshotMs + (leg - 1) * MeteorPeriodMs + hold;
    }

    private void ScheduleLeg(ScriptAccessory a, ulong owner, long token, Plan plan, int leg)
    {
        if (leg > 6 || disposed || generation != token || !meteorMoveStarted) return;
        long due = towerHitTick + DepartureMs(plan, leg, EffectiveOwnPlanningSpeed());
        void Advance()
        {
            lock (gate)
            {
                if (disposed || token != generation || !meteorMoveStarted || runOwner != owner
                    || secondTowerMovePending || guideStage >= leg) return;
                if (a.Data.Me != owner || !EnableGreenMove || greenMoveAborted) meteorMoveEnabled = false;
                long remaining = due - Environment.TickCount64;
                if (remaining > 0) { a.Method.RunDelayed((int)remaining, Advance); return; }
                guideStage = leg;
                if (EnableGreenMove && meteorMoveEnabled) SubmitMeteorStage(a, owner, token, leg);
                ScheduleLeg(a, owner, token, plan, leg + 1);
            }
        }
        Advance();
    }

    private void QueueStageRoute(ScriptAccessory a, Vector3[] route, int stage)
    {
        bool opening = submittedMeteorStage < 0;
        for (int i = 0; i < route.Length; i++)
            if (!GreenMoveToPoint(route[i], a, i == 0 && (!opening || GreenMoveClearQueueBeforeMove))) return;
        submittedMeteorStage = stage;
        if (opening) a.Method.TextInfo("绿玩移动已接管陨石路线", 2500);
    }

    private void SubmitMeteorStage(ScriptAccessory a, ulong owner, long token, int stage)
    {
        if (disposed || token != generation || !meteorMoveStarted || !EnableGreenMove
            || greenMoveAborted || runOwner != owner || a.Data.Me != owner || guideStage != stage
            || submittedMeteorStage >= stage || secondTowerMovePending) return;
        int runner = Array.IndexOf(runnerIds, owner);
        if (runner < 0) return;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == owner);
        if (player?.IsDead == true) { Reset(a); return; }
        var plan = plans[runner];
        if (player != null)
        {
            if (stage > 0 && greenMoveActive && submittedMeteorStage == stage - 1
                && GreenMoveAlongPlannedLeg(a, plan, stage - 1, stage))
            {
                submittedMeteorStage = stage;
                return;
            }
            if (greenMoveAborted) return;
            if (stage == 0 && TryInsideTower(player.Position, plan.Points[0], actualStartTowers[owner],
                    routeHazards, out var inside))
            {
                QueueStageRoute(a, inside, stage);
                return;
            }
            if (TryBuildSafeRoute(player.Position, plan.Points[stage], routeHazards, out var route))
            {
                QueueStageRoute(a, route, stage);
                return;
            }
        }
        a.Method.RunDelayed(50, () =>
        {
            lock (gate) SubmitMeteorStage(a, owner, token, stage);
        });
    }

    private static bool TryOpeningRoute(Vector3 start, Vector3 target, Hazard[] hazards, out Vector3[] route)
    {
        route = Array.Empty<Vector3>();
        if (!Safe(start, hazards) || !Safe(target, hazards)) return false;
        if (SegmentSafe(start, target, hazards)) { route = [target]; return true; }
        // A short bend can reach the drawn first point even when a direct chord clips a hazard.
        return TryBuildSafeRoute(start, target, hazards, out route)
            && PolylineLength(start, route) <= 2 * 3f;
    }

    private void Draw(ScriptAccessory a, ulong id, Plan plan, int runner, Hazard[] hazards,
        string namePrefix = null, int lifetime = RouteLifetime, bool preview = false, Vector3 offset = default)
    {
        string drawPrefix = namePrefix ?? $"{Prefix}{id:X}_";
        for (int i = 0; i < 7; i++)
        {
            var dp = a.Data.GetDefaultDrawProperties();
            dp.Name = $"{drawPrefix}{i}";
            dp.Position = plan.Points[i] + offset;
            dp.Scale = new Vector2(0.55f);
            dp.Color = Safe(plan.Points[i], hazards)
                ? (runner == 0 ? new Vector4(0, 1, 1, 0.85f) : new Vector4(1, 0.65f, 0, 0.85f))
                : a.Data.DefaultDangerColor;
            dp.DestoryAt = lifetime;
            // Production keeps exactly the current viewpoint runner visible.
            // Preview is the manual Mewys comparison test and intentionally shows both.
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Circle, dp,
                p => p.Scale = preview || a.Data.Me == id ? new Vector2(0.55f) : Vector2.Zero);
        }
        if (!preview)
        {
            var initial = a.Data.GetDefaultDrawProperties();
            initial.Name = drawPrefix + "InitialGuide";
            initial.Owner = a.Data.Me;
            initial.TargetPosition = plan.Points[0] + offset;
            initial.Scale = new Vector2(1.1f, 12f);
            initial.ScaleMode = ScaleMode.YByDistance;
            initial.Color = a.Data.DefaultSafeColor;
            initial.DestoryAt = lifetime;
            a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Displacement, initial, p =>
            {
                lock (gate)
                {
                    p.Owner = a.Data.Me;
                    int next = id == runOwner && own29564Received ? guideStage : Math.Min(completed.GetValueOrDefault(id), 6);
                    p.TargetPosition = plan.Points[next] + offset;
                    p.Scale = a.Data.Me == id && !(id == runOwner && secondTowerMovePending) ? new Vector2(1.1f, 12f) : Vector2.Zero;
                }
            });
        }
        // 用安全走廊细线显示陨石路径，避免把相邻落点直接连成弦。
        for (int leg = 1; leg < 7; leg++)
        {
            for (int j = plan.PointIndices[leg - 1]; j < plan.PointIndices[leg]; )
            {
                int next = NextCorridorIndex(plan, j, plan.PointIndices[leg], hazards);
                if (!SegmentSafe(plan.Path[j], plan.Path[next], hazards)) { j = next; continue; }
                var dp = a.Data.GetDefaultDrawProperties();
                dp.Name = $"{drawPrefix}Leg{leg}_{j}";
                dp.Position = plan.Path[j] + offset; dp.TargetPosition = plan.Path[next] + offset;
                dp.Scale = new Vector2(0.3f); dp.ScaleMode = ScaleMode.YByDistance;
                dp.Color = ManualRunnerColor(runner);
                dp.DestoryAt = lifetime;
                a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Line, dp,
                    p => p.Scale = preview || a.Data.Me == id ? new Vector2(0.3f) : Vector2.Zero);
                j = next;
            }
        }
    }

    [ScriptMethod(name: "末颗陨石生成后提前回塔", eventType: EventTypeEnum.AddCombatant,
        eventCondition: ["DataId:12591"], userControl: false)]
    public void OnMeteorSpawn(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            if (!active || !planned || !own29564Received || !meteorMoveStarted || secondTowerMovePending
                || runOwner != a.Data.Me || own25577Count != 6 || guideStage != 6
                || e.SourceId == 0 || own25577Sources.Contains(e.SourceId)) return;
            // Both entities can appear in the same frame. Check this runner's
            // seventh position as well as the observed timing window.
            long elapsed = Environment.TickCount64 - towerHitTick;
            if (elapsed < 8800 || elapsed > 9800) return;
            int runner = Array.IndexOf(runnerIds, runOwner);
            if (runner < 0) return;
            var obj = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == e.SourceId);
            var pos = obj?.Position ?? e.SourcePosition;
            var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == runOwner);
            if (player == null || player.IsDead || !(Distance(pos, plans[runner].Points[6]) <= 2.5f)
                || !(Distance(pos, player.Position) <= 3f)
                || Distance(pos, plans[1 - runner].Points[6]) <= 3f) return;
            StartTowerTransfer(a);
        }
    }

    [ScriptMethod(name: "陨石伤害计数与回塔兜底", eventType: EventTypeEnum.ActionEffect,
        eventCondition: ["ActionId:25577"], userControl: false)]
    public void OnDrop(Event e, ScriptAccessory a)
    {
        lock (gate)
        {
            if (!active || !planned || e.SourceId == 0 || !completed.ContainsKey(e.TargetId)) return;
            // Track viewpoint drawing progress separately from the timed PR queue.
            if (!drops.Add((e.TargetId, e.SourceId))) return;
            completed[e.TargetId] = Math.Min(7, completed[e.TargetId] + 1);
            if (completed[e.TargetId] == 7 && e.TargetId == a.Data.Me)
                a.Method.RemoveDraw($"^{Prefix}{a.Data.Me:X}_");
            if (e.TargetId != a.Data.Me || (runOwner != 0 && runOwner != e.TargetId)
                || own25577Count >= 7 || !own25577Sources.Add(e.SourceId)) return;
            if (++own25577Count != 7) return;
            StartTowerTransfer(a);
        }
    }

    // Both the visible line and GreenMove use the same chords of at most 2°.
    private const int CorridorStride = 4;
    private static int NextCorridorIndex(Plan plan, int cursor, int end, Hazard[] hazards)
    {
        int next = Math.Min(cursor + CorridorStride, end);
        // A 2° chord can bridge the bottom of a 120° turn. Keep the
        // radial minimum in both the rendered polyline and the PR queue.
        if (plan.Degrees == 120)
        {
            var center = new Vector3(100, 0, 100);
            for (int i = cursor + 1; i < next; i++)
            {
                float radius = Distance(plan.Path[i], center);
                if (radius < Distance(plan.Path[i - 1], center)
                    && radius <= Distance(plan.Path[i + 1], center)) next = i;
            }
        }
        return SegmentSafe(plan.Path[cursor], plan.Path[next], hazards) ? next : cursor + 1;
    }

    private bool GreenMoveAlongPlannedLeg(ScriptAccessory a, Plan plan, int fromMeteor, int toMeteor,
        Hazard[] hazards = null, Vector3 offset = default)
    {
        var obstacles = hazards ?? routeHazards;
        if (!TryBuildMovementWaypoints(plan, fromMeteor, toMeteor, obstacles, out var waypoints)
            || waypoints.Length == 0) return false;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == a.Data.Me);
        if (player == null || player.IsDead) return false;
        // A delayed opening can still be queued when the first leg is due.
        // Replace that pending target only if the next drawn chord is safe
        // from the actual position. Never send Stop between meteor stages.
        bool replaceOpening = plan.Degrees == 120 && fromMeteor == 0
            && Distance(player.Position - offset, plan.Points[0]) > 0.15f
            && SegmentSafe(player.Position - offset, waypoints[0], obstacles);
        bool firstWaypoint = true;
        foreach (var waypoint in waypoints)
        {
            if (!GreenMoveToPoint(waypoint + offset, a, clearQueue: firstWaypoint && replaceOpening,
                    waitForQueuedCast: firstWaypoint && GreenMoveWaitForQueuedCast)) return false;
            firstWaypoint = false;
        }
        return true;
    }

    private static bool TryBuildMovementWaypoints(Plan plan, int fromMeteor, int toMeteor,
        Hazard[] hazards, out Vector3[] waypoints)
    {
        waypoints = Array.Empty<Vector3>();
        if (fromMeteor < 0 || toMeteor >= 7 || fromMeteor >= toMeteor
            || plan.PointIndices == null || plan.PointIndices.Length != 7
            || plan.Path == null || plan.Path.Length == 0 || hazards == null || hazards.Length != 8)
            return false;

        int cursor = plan.PointIndices[fromMeteor];
        int end = plan.PointIndices[toMeteor];
        if (cursor < 0 || end >= plan.Path.Length || end < cursor) return false;
        var targets = new List<Vector3>();
        while (cursor < end)
        {
            int next = NextCorridorIndex(plan, cursor, end, hazards);
            if (next <= cursor || !SegmentSafe(plan.Path[cursor], plan.Path[next], hazards))
                return false;
            targets.Add(plan.Path[next]);
            cursor = next;
        }
        waypoints = targets.ToArray();
        return true;
    }

    // Karlin's P2 script assigns second towers by the other meteor runner's
    // index in p2StoneTeam, whose members encode the ordered eight tower slots.
    public static bool TryGetKarlinMeteorTeam(int first, int second, out int[] team)
    {
        if (first > second) (first, second) = (second, first);
        team = (first, second) switch
        {
            (0, 3) => [0, 4, 5, 1, 3, 7, 6, 2],
            (4, 7) => [4, 0, 5, 1, 7, 3, 6, 2],
            (0, 1) => [0, 4, 7, 3, 1, 5, 6, 2],
            (4, 5) => [4, 0, 7, 3, 5, 1, 6, 2],
            (0, 2) => [0, 4, 7, 3, 2, 6, 5, 1],
            (4, 6) => [4, 0, 7, 3, 6, 2, 5, 1],
            (1, 3) => [3, 7, 4, 0, 1, 5, 6, 2],
            (5, 7) => [7, 3, 4, 0, 5, 1, 6, 2],
            (2, 3) => [4, 0, 3, 7, 5, 1, 2, 6],
            (6, 7) => [4, 0, 7, 3, 5, 1, 6, 2],
            (1, 2) => [2, 6, 7, 3, 1, 5, 4, 0],
            (5, 6) => [6, 2, 7, 3, 5, 1, 4, 0],
            _ => Array.Empty<int>(),
        };
        return team.Length == 8;
    }

    private static Hazard[] CurrentHazards(ScriptAccessory a) => a.Data.Objects
        .Where(o => o != null && o.DataId is FireObject or IceObject)
        .Select(o => new Hazard(o.Position, 7f))
        .ToArray();

    private static void DrawSecondTower(ScriptAccessory a, ulong owner, Vector3 target)
    {
        var dp = a.Data.GetDefaultDrawProperties();
        dp.Name = $"{Prefix}SecondTower_{owner:X}";
        dp.Position = target;
        dp.Scale = new Vector2(3f);
        dp.Color = a.Data.DefaultSafeColor;
        dp.DestoryAt = RouteLifetime;
        a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Circle, dp,
            p => p.Scale = a.Data.Me == owner ? new Vector2(3f) : Vector2.Zero);
        var arrow = a.Data.GetDefaultDrawProperties();
        arrow.Name = $"{Prefix}SecondTowerGuide_{owner:X}";
        arrow.Owner = owner;
        arrow.TargetPosition = target;
        arrow.Scale = new Vector2(1.1f, 12f);
        arrow.ScaleMode = ScaleMode.YByDistance;
        arrow.Color = a.Data.DefaultSafeColor;
        arrow.DestoryAt = RouteLifetime;
        a.Method.SendDraw(DrawModeEnum.Imgui, DrawTypeEnum.Displacement, arrow,
            p => p.Scale = a.Data.Me == owner ? new Vector2(1.1f, 12f) : Vector2.Zero);
    }

    // Karlin P2: each meteor runner takes the other runner's position in
    // p2StoneTeam, rotated from north by 45 degrees per slot.
    public static Vector3 KarlinSecondTower(int[] team, int otherRunnerPartyIndex)
    {
        if (team == null || team.Length != 8) return default;
        int position = Array.IndexOf(team, otherRunnerPartyIndex);
        if (position < 0) return default;
        return Point(18f, MathF.PI / 4 * position);
    }

    private static Vector3 SecondTowerForStart(Vector3 startTower)
    {
        int quadrant = ((int)MathF.Round(Angle(startTower) / (MathF.PI / 2)) % 4 + 4) % 4;
        return Point(18f, (quadrant + 2) * MathF.PI / 2) with { Y = startTower.Y };
    }

    // Use a single graph search for the whole tower circle. Each reached node
    // can enter the near edge or approach a different side around a voidzone.
    private const float TowerEntryRadius = 2.7f;
    private static bool TryTowerRoute(Vector3 start, Vector3 tower, Hazard[] hazards,
        float budget, out Vector3[] route)
    {
        bool center = TryBuildSafeRoute(start, tower, hazards, out route);
        if (center && PolylineLength(start, route) <= budget) return true;
        if (TryBuildSafeRoute(start, tower, hazards, out var entry, TowerEntryRadius))
        {
            route = entry;
            return true;
        }
        return center;
    }

    private bool TryTransferWithTolerance(Vector3 start, Vector3 tower, Hazard[] hazards,
        float budget, out Vector3[] route)
    {
        // PR may turn up to its arrival tolerance before the waypoint.
        // Prefer a buffered corner if doing so still gets us to the tower in time.
        float extra = Math.Min(EffectiveGreenMoveTolerance, 0.15f);
        var buffered = hazards.Select(h => new Hazard(h.Center,
            Math.Min(h.Radius + extra, Math.Max(h.Radius, Distance(start, h.Center) - Margin - 0.001f)))).ToArray();
        if (TryTowerRoute(start, tower, buffered, budget, out route)
            && PolylineLength(start, route) <= budget) return true;
        if (TryBuildSafeRoute(start, tower, buffered, out route, TowerEntryRadius, fine: true)
            && PolylineLength(start, route) <= budget) return true;
        return TryTowerRoute(start, tower, hazards, budget, out route);
    }

    private void StartTowerTransfer(ScriptAccessory a)
    {
        if (secondTowerMovePending || !active) return;
        ulong me = a.Data.Me;
        meteorMoveStarted = false;
        int runner = Array.IndexOf(runnerIds, me);
        if (runner < 0 || runner >= secondTowerTargets.Length) return;
        var target = secondTowerTargets[runner];
        DrawSecondTower(a, me, target);
        secondTowerMovePending = true;
        if (!EnableGreenMove || !meteorMoveEnabled || greenMoveAborted || !own29564Received || runOwner != me) return;
        TryTransfer(a, me, target, generation, Environment.TickCount64);
    }

    private void TryTransfer(ScriptAccessory a, ulong owner, Vector3 tower, long token, long started)
    {
        if (disposed || generation != token || !secondTowerMovePending || !EnableGreenMove
            || greenMoveAborted || a.Data.Me != owner || runOwner != owner) return;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == owner);
        if (player?.IsDead == true) { Reset(a); return; }
        var hazards = CurrentHazards(a);
        float seconds = Math.Max(0, TowerTransferWindowSeconds - NetworkReserveSeconds - (Environment.TickCount64 - started) / 1000f);
        if (player == null || !TryTransferWithTolerance(player.Position, tower, hazards,
                EffectiveOwnPlanningSpeed() * seconds, out var route))
        {
            // Never cross a live hazard to force a transfer. A despawn or an
            // updated position can open the path before the tower resolves.
            a.Method.RunDelayed(80, () =>
            {
                lock (gate) TryTransfer(a, owner, tower, token, started);
            });
            return;
        }

        // The three-second budget chooses the goal. It never cancels movement.
        for (int i = 0; i < route.Length; i++)
            if (!GreenMoveToPoint(route[i], a, clearQueue: i == 0, waitForQueuedCast: false)) return;
    }

    [ScriptMethod(name: "本人第二轮塔结算后停止移动", eventType: EventTypeEnum.ActionEffect,
        eventCondition: ["ActionId:28651"], userControl: false)]
    public void OnSecondTowerResolved(Event e, ScriptAccessory a)
    {
        if (e.TargetId != a.Data.Me) return;
        lock (gate)
        {
            if (!planned || !active || !runnerIds.Contains(e.TargetId)
                || (runOwner != 0 && runOwner != e.TargetId)) return;
            active = planned = meteorMoveStarted = secondTowerMovePending = false;
            generation++;
            a.Method.RemoveDraw("^" + Prefix);
            // Failed Stop IPC remains active for the watchdog to retry.
            greenMoveAborted = true;
            GreenMoveStopAndClear(a, force: greenMoveActive);
        }
    }

    private static bool TryBuildSafeRoute(Vector3 start, Vector3 destination, Hazard[] hazards, out Vector3[] route, float entryRadius = 0, bool fine = false)
    {
        route = Array.Empty<Vector3>();
        // P2's ice/fire object set may despawn between the seventh comet and the
        // tower movement. Use only hazards still present in the live object table.
        if (hazards == null || !Safe(start, hazards)
            || !float.IsFinite(destination.X) || !float.IsFinite(destination.Z)) return false;
        if (entryRadius == 0 && !Safe(destination, hazards)) return false;
        Vector3 NearPoint(Vector3 p)
        {
            float d = Distance(p, destination);
            return d <= entryRadius ? p : Vector3.Lerp(destination, p, entryRadius / d);
        }
        var direct = NearPoint(start);
        if (SegmentSafe(start, direct, hazards)) { route = [direct]; return true; }

        var nodes = new List<Vector3> { start, destination };
        int samples = fine ? 180 : 72;
        if (entryRadius > 0)
        {
            for (int i = 0; i < samples; i++)
            {
                float angle = i * MathF.Tau / samples;
                var candidate = destination + new Vector3(MathF.Sin(angle), 0, -MathF.Cos(angle)) * entryRadius;
                if (Safe(candidate, hazards)) nodes.Add(candidate);
            }
        }
        float[] radii = fine ? [18f, 18.5f, 19.0f, 19.5f, 19.8f, 20.05f, 20.35f, 20.58f]
            : [19.0f, 19.8f, 20.35f, 20.58f];
        for (int radiusIndex = 0; radiusIndex < radii.Length; radiusIndex++)
            for (int step = 0; step < samples; step++)
            {
                var candidate = Point(radii[radiusIndex], step * MathF.Tau / samples);
                if (fine && Distance(start, candidate) + Distance(candidate, destination)
                    > Distance(start, destination) + 5f) continue;
                if (Safe(candidate, hazards)) nodes.Add(candidate);
            }

        Vector3 entryPoint = destination;
        int count = nodes.Count;
        var costs = Enumerable.Repeat(float.PositiveInfinity, count).ToArray();
        var previous = Enumerable.Repeat(-1, count).ToArray();
        var visited = new bool[count];
        costs[0] = 0;
        for (int iteration = 0; iteration < count; iteration++)
        {
            int current = -1;
            for (int i = 0; i < count; i++)
                if (!visited[i] && (current < 0 || costs[i] < costs[current])) current = i;
            if (current < 0 || float.IsPositiveInfinity(costs[current])) break;
            if (current == 1) break;
            visited[current] = true;
            if (entryRadius > 0)
            {
                var near = NearPoint(nodes[current]);
                float through = costs[current] + Distance(nodes[current], near);
                if (through < costs[1] && SegmentSafe(nodes[current], near, hazards))
                {
                    entryPoint = near;
                    costs[1] = through;
                    previous[1] = current;
                }
            }
            for (int next = entryRadius > 0 ? 2 : 1; next < count; next++)
            {
                if (visited[next] || next == current) continue;
                float distance = Distance(nodes[current], nodes[next]);
                if (distance > Boundary * 2f || costs[current] + distance >= costs[next]) continue;
                if (!SegmentSafe(nodes[current], nodes[next], hazards)) continue;
                costs[next] = costs[current] + distance;
                previous[next] = current;
            }
        }
        if (previous[1] < 0) return false;
        nodes[1] = entryPoint;
        var reversed = new List<Vector3>();
        for (int node = 1; node != 0; node = previous[node])
        {
            if (node < 0 || previous[node] < 0) return false;
            if (reversed.Count == 0 || reversed[^1] != nodes[node]) reversed.Add(nodes[node]);
        }
        reversed.Reverse();
        route = reversed.ToArray();
        return route.Length > 0 && Distance(route[^1], destination) <= entryRadius + 0.001f;
    }

    private bool GreenMoveToPoint(Vector3 target, ScriptAccessory a, bool clearQueue, bool? waitForQueuedCast = null)
    {
        if (!EnableGreenMove || greenMoveAborted || disposed) return false;
        if (!float.IsFinite(target.X) || !float.IsFinite(target.Y) || !float.IsFinite(target.Z)) return false;
        var player = a.Data.Objects.FirstOrDefault(o => o != null && o.GameObjectId == a.Data.Me);
        if (player == null || player.IsDead) return false;
        if (greenMoveActive && greenMoveOwner != a.Data.Me) return false;
        try
        {
            // MoveToPoint REPLACES PR's route. AppendPoint preserves every bend
            // already submitted, even when the preceding leg is still running.
            string operation = clearQueue ? "MoveToPoint" : "AppendPoint";
            if (clearQueue) GreenMoveClearQueue();
            greenMoveOwner = a.Data.Me;
            greenMoveTerritory = clientState?.TerritoryType ?? 0;
            greenMoveMap = clientState?.MapId ?? 0;
            greenMoveActive = true; // Failed IPC may have partially accepted input.
            GreenMoveInvoke6(
                operation,
                ref (clearQueue ? ref greenMoveToPointSub : ref greenMoveAppendPointSub),
                ref (clearQueue ? ref greenMoveToPointInvoke : ref greenMoveAppendPointInvoke),
                target,
                EffectiveGreenMoveTolerance,
                float.IsFinite(GreenMoveSpeedMultiplier) && GreenMoveSpeedMultiplier > 0f ? GreenMoveSpeedMultiplier : 1f,
                GreenMoveIgnoreY,
                Math.Max(0, GreenMoveMaxCastWaitMs),
                waitForQueuedCast ?? GreenMoveWaitForQueuedCast);
            return true;
        }
        catch (Exception ex)
        {
            greenMoveAborted = true;
            WarnGreenMoveFailure(a, ex);
            GreenMoveStopAndClear(a, force: true);
            return false;
        }
    }

    private void GreenMoveClearQueue()
    {
        GreenMoveInvokeAction0("ClearQueue", ref greenMoveClearQueueSub, ref greenMoveClearQueueInvoke);
    }

    private void GreenMoveStopAndClear(ScriptAccessory a, bool force = false)
    {
        if (!greenMoveActive && !force) return;
        // ClearQueue keeps the current point running. Always attempt Stop even
        // if clearing throws; keep ownership on failure so the watchdog retries.
        try { GreenMoveClearQueue(); }
        catch (Exception ex) { WarnGreenMoveFailure(a, ex); }
        try
        {
            GreenMoveInvokeAction0("Stop", ref greenMoveStopSub, ref greenMoveStopInvoke);
            greenMoveActive = false;
            greenMoveOwner = 0;
        }
        catch (Exception ex) { WarnGreenMoveFailure(a, ex); }
    }

    private void WarnGreenMoveFailure(ScriptAccessory a, Exception ex)
    {
        if (warnedGreenMove) return;
        warnedGreenMove = true;
        a.Method.SendChat("/e PR GreenMove IPC调用失败，请确认PromeRotation已加载且GreenMove IPC已注册。");
        a.Log.Error("PromeRotation GreenMove调用失败：" + ex.Message);
    }

    private static void GreenMoveInvoke6<T1>(
        string name, ref object subscriber, ref MethodInfo invoke,
        T1 target, float tolerance, float speed, bool ignoreY,
        int maxCastWaitMs, bool waitForQueuedCast)
    {
        if (subscriber == null || invoke == null)
        {
            subscriber = CreateGreenMoveSubscriber<T1, float, float, bool, int, bool, object>(GreenMovePrefix + name);
            invoke = subscriber.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "InvokeAction" && m.GetParameters().Length == 6)
                ?? throw new MissingMethodException($"{name} missing InvokeAction.");
        }
        try { invoke.Invoke(subscriber, new object[] { target, tolerance, speed, ignoreY, maxCastWaitMs, waitForQueuedCast }); }
        catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }

    private static void GreenMoveInvokeAction0(string name, ref object subscriber, ref MethodInfo invoke)
    {
        if (subscriber == null || invoke == null)
        {
            subscriber = CreateGreenMoveSubscriber<object>(GreenMovePrefix + name);
            invoke = subscriber.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "InvokeAction" && m.GetParameters().Length == 0)
                ?? throw new MissingMethodException($"{name} missing InvokeAction.");
        }
        try { invoke.Invoke(subscriber, Array.Empty<object>()); }
        catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
    }

    private static object CreateGreenMoveSubscriber<TRet>(string name)
    {
        var plugin = GetKodakkuPluginInterface();
        var method = plugin.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "GetIpcSubscriber" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1)
            ?? throw new MissingMethodException("GetIpcSubscriber<TRet> not found.");
        return method.MakeGenericMethod(typeof(TRet)).Invoke(plugin, new object[] { name })
            ?? throw new InvalidOperationException($"{name} subscriber is null.");
    }

    private static object CreateGreenMoveSubscriber<T1, T2, T3, T4, T5, T6, TRet>(string name)
    {
        var plugin = GetKodakkuPluginInterface();
        var method = plugin.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
            .FirstOrDefault(m => m.Name == "GetIpcSubscriber" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 7)
            ?? throw new MissingMethodException("GetIpcSubscriber<T1,T2,T3,T4,T5,T6,TRet> not found.");
        return method.MakeGenericMethod(typeof(T1), typeof(T2), typeof(T3), typeof(T4), typeof(T5), typeof(T6), typeof(TRet))
                .Invoke(plugin, new object[] { name })
            ?? throw new InvalidOperationException($"{name} subscriber is null.");
    }

    private static object GetKodakkuPluginInterface()
    {
        var service = typeof(ScriptAccessory).Assembly.GetType("KodakkuAssist.Data.Service")
            ?? throw new TypeLoadException("KodakkuAssist.Data.Service not found.");
        var property = service.GetProperty("PluginInterface", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMemberException("KodakkuAssist.Data.Service.PluginInterface not found.");
        return property.GetValue(null) ?? throw new InvalidOperationException("KodakkuAssist PluginInterface is null.");
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            UnregisterTestInputs();
            if (accessory != null) { Reset(accessory); accessory.Method.RemoveDraw("^" + ManualPrefix); }
            accessory = null;
        }
    }

    public readonly record struct Hazard(Vector3 Center, float Radius);
    public sealed record Plan(Vector3[] Points, float Degrees, float Length, Vector3[] Path, int[] PointIndices);
    private const float Margin = 0.35f, Boundary = 20.65f, CorridorFloor = 18.2f;
    private static float Distance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
    // Relative to own 29564. ARR position samples precede 25577 by ~1.1 s.
    // Dispatch all legs from one monotonic clock so callback delays don't accumulate.
    private const int MeteorPeriodMs = 1428, FirstSnapshotMs = 330, NetworkReserveMs = 150;
    private const float MeteorIntervalSeconds = MeteorPeriodMs / 1000f;
    private const float MeteorMinimumSeparation = 6f;
    private const float NetworkReserveSeconds = NetworkReserveMs / 1000f;
    private const float MovementBudgetRatio = (MeteorPeriodMs - NetworkReserveMs) / (float)MeteorPeriodMs;
    // ARR seventh hit -> tower hit was 3.276 to 3.413 s. Keep the existing 3 s ceiling.
    private const float TowerTransferWindowSeconds = 3f;
    private const float TowerTransferReserveMeters = 0.1f;
    private const float TerminalPointMaxDistance = 8f;
    private static bool CadenceFits(Plan plan, float speed)
    {
        float maxDistance = NormalizePlanningSpeed(speed) * MeteorIntervalSeconds * MovementBudgetRatio;
        for (int i = 1; i < 7; i++)
        {
            float straight = Distance(plan.Points[i - 1], plan.Points[i]);
            if (straight < MeteorMinimumSeparation || straight > maxDistance) return false;
            float routeLength = 0;
            for (int j = plan.PointIndices[i - 1] + 1; j <= plan.PointIndices[i]; j++)
                routeLength += Distance(plan.Path[j - 1], plan.Path[j]);
            if (routeLength > maxDistance) return false;
        }
        return true;
    }
    private static float NormalizePlanningSpeed(float speed) => float.IsFinite(speed) ? Math.Clamp(speed, 3f, 12f) : 6f;
    private float EffectiveOwnPlanningSpeed()
    {
        float speed = NormalizePlanningSpeed(PlanningSpeed);
        if (EnableGreenMove && float.IsFinite(GreenMoveSpeedMultiplier) && GreenMoveSpeedMultiplier > 0)
            speed *= Math.Clamp(GreenMoveSpeedMultiplier, 0.5f, 1.5f);
        return speed;
    }
    private static float PolylineLength(Vector3 start, Vector3[] points)
    {
        float length = 0;
        var previous = start;
        foreach (var point in points ?? Array.Empty<Vector3>())
        {
            length += Distance(previous, point);
            previous = point;
        }
        return length;
    }
    private static float TargetMeteorStep(float degrees, float maxStep)
    {
        float preferred = degrees switch
        {
            <= 120 => 5.6f,
            <= 150 => 6.0f,
            <= 180 => 6.3f,
            <= 210 => 6.6f,
            _ => 6.9f,
        };
        return Math.Clamp(Math.Min(preferred, maxStep), MeteorMinimumSeparation + 0.05f, 8.5f);
    }
    private static float PartnerStartAngleBand(Vector3 startTower, Vector3 partnerStartTower)
    {
        float degrees = Wrap(Angle(partnerStartTower) - Angle(startTower)) * 180f / MathF.PI;
        float[] bands = [120, 150, 180, 210, 240];
        return bands.OrderBy(value => MathF.Abs(value - degrees)).First();
    }
    private bool TryPlanPairForConfiguredSpeeds(Vector3[] towers, Hazard[] hazards, out Plan[] plans,
        int? angle, int ownRunner, Vector3[] towerTargets = null)
    {
        float ownSpeed = EffectiveOwnPlanningSpeed();
        float partnerSpeed = NormalizePlanningSpeed(PartnerPlanningSpeed);
        bool planned = TryPlanPair(towers, hazards, out plans, angle,
            ownRunner == 1 ? partnerSpeed : ownSpeed,
            ownRunner == 1 ? ownSpeed : partnerSpeed,
            towerTargets?.Length == 2 ? towerTargets[0] : null, towerTargets?.Length == 2 ? towerTargets[1] : null);
        return planned;
    }

    // Intersect each ray with the outer edges of the live ice/fire circles.
    // The 0.08 m allowance protects the straight PR chords between samples.
    private const float ShortFloor = 15f;
    private static float[] ShortCorridorRadii(float start, int count, Hazard[] hazards)
    {
        var radii = Enumerable.Repeat(ShortFloor, count).ToArray();
        foreach (var h in hazards)
        {
            float d = Distance(h.Center, new(100, 0, 100));
            float clearance = h.Radius + Margin + 0.08f;
            float bearing = Angle(h.Center);
            for (int i = 0; i < count; i++)
            {
                float projection = d * MathF.Cos(start + i * MathF.PI / 360 - bearing);
                float disc = clearance * clearance - (d * d - projection * projection);
                if (projection <= 0 || disc <= 0) continue;
                float outside = projection + MathF.Sqrt(disc);
                radii[i] = Math.Max(radii[i], Math.Min(Boundary - 0.02f, outside));
            }
        }
        return radii;
    }

    private const int ContourEndTicks = 209; // 104.5° from our start
    private const int ContourLeadDegrees = 4;

    // Sample clockwise at 0.5°. The first and seventh drops stay on the
    // contour. Try offsetting isolated drops 2..6 when six chords do not fit.
    private static IEnumerable<Plan> ContourRoutes120(Vector3 tower, Hazard[] hazards, float speed,
        bool extraDetour = false)
    {
        const float da = MathF.PI / 360;
        // Leave the end of the sector for the partner's first meteor.
        // Pair scoring below still checks all distances between the 14 drops.
        float bearing = Angle(tower);
        float[] lifts = [1.5f, 2.4f, 3f, 3.6f, 4.5f, 5.5f];
        float[] spacings = [MeteorMinimumSeparation + 0.30f, MeteorMinimumSeparation + 0.26f,
            MeteorMinimumSeparation + 0.23f, MeteorMinimumSeparation + 0.20f];
        foreach (int opening in new[] { -2 * ContourLeadDegrees, -7, -6, -4, -2, -1, 0, 1, 2, 4, 5, 6 })
        {
            float start = bearing + opening * da;
            var radii = ShortCorridorRadii(start, ContourEndTicks + 1 - opening, hazards);
            if (Distance(tower, Point(radii[0], start)) > 2.9f) continue;
            float maxLift = Boundary - 0.05f - radii.Min();
            for (int mask = 0; mask < 64; mask += 2)
            {
                // Offset at most two non-adjacent drops. Only consider a
                // third if none of these routes can reach the assigned tower.
                if ((mask & (mask >> 1)) != 0 || (BitOperations.PopCount((uint)mask) > 2) != extraDetour)
                    continue;
                foreach (float lift in lifts)
                {
                    foreach (float spacing in spacings)
                    {
                        var p = ShortDetour(start, 120, radii, lift, spacing, mask, tower);
                        if (p != null && OpeningSpacingPenalty(p, tower, speed) == 0
                            && HasCorridorBends(p, hazards) && PairPlanSafe([p], hazards))
                            yield return p;
                    }
                    if (mask == 0 || lift >= maxLift) break;
                }
            }
        }
    }

    private static readonly float[] HalfDegreeCosines =
        Enumerable.Range(0, 361).Select(i => MathF.Cos(i * (MathF.PI / 360))).ToArray();

    private static Plan ShortDetour(float start, float band, float[] inner, float lift,
        float spacing, int liftedDrops, Vector3? tower = null)
    {
        const float da = MathF.PI / 360;
        float Radius(int j, int leg) => (liftedDrops & (1 << leg)) != 0
            ? Math.Max(inner[j], Math.Min(Boundary - 0.05f, inner[j] + lift)) : inner[j];
        // Reject runs without room for all seven drops before computing
        // any intermediate drawing or movement nodes.
        Span<int> stops = stackalloc int[7];
        stops[0] = 0;
        for (int leg = 1; leg <= 6; leg++)
        {
            int from = stops[leg - 1];
            float r0 = Radius(from, leg - 1);
            int to = from + 1;
            for (; to < inner.Length; to++)
            {
                float r = Radius(to, leg);
                float chordSq = r0 * r0 + r * r - 2 * r0 * r * HalfDegreeCosines[to - from];
                if (chordSq < spacing * spacing) continue;
                if (leg == 1 && tower.HasValue && Distance(tower.Value, Point(r, start + to * da))
                    < MeteorMinimumSeparation + 0.20f) continue;
                break;
            }
            if (to == inner.Length) return null;
            // A late tower event may leave the first drop anywhere on
            // the way to its guide. Test the entire approach, including
            // a center start, before spending time building this candidate.
            if (leg == 1 && tower.HasValue)
            {
                Vector3 first = Point(r0, start), second = Point(Radius(to, leg), start + to * da);
                Vector3 direction = first - tower.Value;
                direction.Y = 0;
                float t = Vector3.Dot(second - tower.Value, direction) / Math.Max(1e-6f, direction.LengthSquared());
                Vector3 nearest = tower.Value + Math.Clamp(t, 0, 1) * direction;
                if (Distance(nearest, second) < MeteorMinimumSeparation + 0.20f) return null;
            }
            stops[leg] = to;
        }
        var path = new Vector3[stops[6] + 1];
        var points = new Vector3[7];
        points[0] = path[0] = Point(inner[0], start);
        float length = 0;
        for (int leg = 1; leg <= 6; leg++)
        {
            int from = stops[leg - 1], to = stops[leg];
            float r0 = Radius(from, leg - 1), r1 = Radius(to, leg);
            // Keep both endpoints on their chosen positions. Pull the line
            // back to the buffered edge as soon as the detour allows.
            float numerator = r0 * r1 * MathF.Sin((to - from) * da);
            for (int j = from + 1; j <= to; j++)
            {
                float chord = numerator / (r0 * MathF.Sin((j - from) * da) + r1 * MathF.Sin((to - j) * da));
                float t = (float)(j - from) / (to - from);
                float pull = (band == 120 ? 1.20f : 0.55f) * 4 * t * (1 - t);
                float radius = j == to ? r1 : Math.Max(inner[j], chord - pull);
                if (band == 120)
                {
                    float rise = (r0 - inner[from]) * (1 - t) + (r1 - inner[to]) * t;
                    radius = Math.Min(radius, inner[j] + rise);
                }
                var next = Point(radius, start + j * da);
                length += Distance(path[j - 1], next);
                path[j] = next;
            }
            points[leg] = path[to];
        }
        return new Plan(points, band, length, path, stops.ToArray());
    }

    // Prefer the least extra distance to a real hazard boundary across both the
    // seven planned drops and the intervening path, subject to pair feasibility.
    private static float CorridorGap(Plan plan, Hazard[] hazards)
    {
        if (plan.Degrees >= 180) return 0;
        float Gap(Vector3 p)
        {
            float nearest = float.PositiveInfinity;
            foreach (var h in hazards) nearest = Math.Min(nearest, Distance(p, h.Center) - h.Radius);
            return Math.Max(0, nearest - Margin);
        }
        float sum = 0;
        for (int i = 0; i < plan.Path.Length; i += CorridorStride) sum += Gap(plan.Path[i]);
        return 0.5f * (sum / ((plan.Path.Length + CorridorStride - 1) / CorridorStride)
            + plan.Points.Average(Gap));
    }

    // Apply before ranking, including the least-violation fallback. Ignore the
    // opening leg so an outward start followed by a single circle cannot pass.
    private static bool HasCorridorBends(Plan plan, Hazard[] hazards)
    {
        if (plan == null) return false;
        var center = new Vector3(100, 0, 100);
        float low = float.PositiveInfinity, high = 0;
        for (int i = 1; i < plan.Points.Length; i++)
        {
            float radius = Distance(plan.Points[i], center);
            low = Math.Min(low, radius);
            high = Math.Max(high, radius);
        }
        if (high - low < 0.65f) return false;
        // Check the same vertices that are drawn and sent to GreenMove.
        low = high = Distance(plan.Points[1], center);
        bool inward = false, outward = false;
        int cursor = plan.PointIndices[1];
        for (int leg = 2; leg < 7; leg++)
        {
            int end = plan.PointIndices[leg];
            while (cursor < end)
            {
                cursor = NextCorridorIndex(plan, cursor, end, hazards);
                float radius = Distance(plan.Path[cursor], center);
                inward |= high - radius >= 1f;
                outward |= radius - low >= 1f;
                if (inward && outward) return true;
                low = Math.Min(low, radius);
                high = Math.Max(high, radius);
            }
        }
        return false;
    }

    // Build a smooth arc tangent to each protruding ice/fire circle. The adjoining
    // circle is tangent to the inner radius on the ray halfway between the peaks.
    // Both arcs have the same tangent at the join, including at the inner radius.
    private static Plan TangentArc(Vector3 tower, float band, float opening, float step, Hazard[] hazards)
    {
        float start = Angle(tower) + opening * MathF.PI / 180f;
        const float width = MathF.PI / 4;
        float increment = MathF.PI / 360;
        int count = (int)MathF.Ceiling(6 * step / CorridorFloor / increment) + 3;
        var radii = Enumerable.Repeat(CorridorFloor, count).ToArray();
        foreach (var h in hazards)
        {
            float d = Distance(h.Center, new(100, 0, 100));
            float clearance = h.Radius + Margin + 0.08f;
            if (d + clearance <= CorridorFloor) continue;
            float gap = CorridorFloor - clearance;
            float projected = d * MathF.Cos(width);
            if (gap <= projected || d + clearance >= Boundary) return null;
            // Internal tangency: |hazard - arcCenter| = arcRadius - clearance.
            float shift = (d * d - gap * gap) / (2 * (gap - projected));
            float arcRadius = CorridorFloor + shift;
            float join = MathF.Atan2(clearance * shift * MathF.Sin(width),
                d * (arcRadius - clearance) + clearance * (d + shift * MathF.Cos(width)));
            float bearing = Angle(h.Center);
            for (int i = 0; i < count; i++)
            {
                float delta = MathF.Abs(MathF.IEEERemainder(start + increment * i - bearing, MathF.Tau));
                if (delta >= width) continue;
                bool peak = delta <= join;
                float angle = peak ? delta : width - delta;
                float offset = peak ? d : -shift;
                float radius = peak ? clearance : arcRadius;
                float lateral = offset * MathF.Sin(angle);
                float outer = offset * MathF.Cos(angle) + MathF.Sqrt(Math.Max(0, radius * radius - lateral * lateral));
                radii[i] = Math.Max(radii[i], outer);
            }
        }
        return SpaceByPathLength(start, band, step, radii);
    }

    private static Plan SpaceByPathLength(float start, float band, float step, float[] radii)
    {
        var path = new List<Vector3> { Point(radii[0], start) };
        var points = new Vector3[7];
        points[0] = path[0];
        var indices = new int[7];
        float length = 0;
        int leg = 1;
        for (int i = 1; i < radii.Length; i++)
        {
            var next = Point(radii[i], start + i * MathF.PI / 360);
            float delta = Distance(path[^1], next);
            if (length + delta >= leg * step)
            {
                var point = Vector3.Lerp(path[^1], next, (leg * step - length) / delta);
                points[leg] = point;
                indices[leg] = path.Count;
                path.Add(point);
                if (++leg == 7) return new Plan(points, band, step * 6, path.ToArray(), indices);
            }
            length += delta;
            path.Add(next);
        }
        return null;
    }

    private static Plan[] BuildBestReferencePair(Vector3[] towers, Hazard[] hazards,
        float firstSpeed, float secondSpeed, Vector3[] towerTargets, out double bestScore)
    {
        bestScore = double.PositiveInfinity;
        if (towers?.Length != 2 || hazards?.Length != 8 || towerTargets?.Length != 2)
            return null;

        var openings = new[] { -8f, -6f, -4f, -2f, 0f, 2f, 4f, 6f, 8f };
        var endings = Enumerable.Range(-3, 7).Select(i => i * 8f).ToArray();
        var transfers = new Dictionary<Plan, bool>();
        bool CanEnter(Plan p, int runner, float speed)
        {
            if (!transfers.TryGetValue(p, out bool fits))
                transfers[p] = fits = TowerEntryFits(p.Points[6], towerTargets[runner], hazards, speed);
            return fits;
        }
        // Keep the tower-directed options. Also try six physically runnable
        // intervals when matching the tower arc would require a higher speed.
        Plan[] ReferenceOptions(int runner, float speed)
        {
            var options = new List<Plan>();
            float band = PartnerStartAngleBand(towers[runner], towers[1 - runner]);
            if (band == 120)
            {
                foreach (bool extraDetour in new[] { false, true })
                {
                    var candidates = ContourRoutes120(towers[runner], hazards, speed, extraDetour).ToArray();
                    options.AddRange(candidates);
                    if (candidates.Any(p => Fits(p, towers[runner], towerTargets[runner], hazards, speed)
                        && CanEnter(p, runner, speed))) return options.ToArray();
                }
            }
            float fullStep = NormalizePlanningSpeed(speed) * MeteorIntervalSeconds;
            float budget = fullStep * MovementBudgetRatio;
            foreach (float open in openings)
            {
                foreach (float end in endings)
                    options.AddRange(Candidates(towers[runner], towers[1 - runner], hazards,
                        open, end, speed, towerTargets[runner]));
                foreach (float step in new[] { 6.5f, 7.1f, budget - 0.22f, fullStep - 0.22f })
                    options.AddRange(Candidates(towers[runner], towers[1 - runner], hazards,
                        open, 0, speed, towerTargets[runner], legBudget: step));
            }
            // Sweep equal-angle arcs at finer offsets. Use the actual safe
            // radius to cap the six legs, not the distance between endpoints.
            if (band >= 180)
            {
                foreach (float open in new[] { -5f, -3f, 1f, 3f, 4.5f, 5f })
                    foreach (float step in new[] { 6.65f, 7.2f, budget - 0.1f, budget, fullStep - 0.40f, fullStep - 0.15f })
                    {
                        var arc = CircularArc(Angle(towers[runner]) + open * MathF.PI / 180,
                            band - open, band, hazards, step);
                        if (arc != null && PairPlanSafe([arc], hazards)) options.Add(arc);
                    }
                // Only shorten the curve when no concentric arc gets this runner
                // into the assigned tower at the configured speed with live hazards.
                if (!options.Any(p => Fits(p, towers[runner], towerTargets[runner], hazards, speed)
                    && CanEnter(p, runner, speed)))
                {
                    foreach (float open in new[] { 3f, 4f, 5f, 6f, 7f, 8f })
                        foreach (float step in new[] { budget, fullStep - 0.22f, fullStep - 0.10f, fullStep - 0.04f })
                        {
                            var arc = TangentArc(towers[runner], band, open, step, hazards);
                            if (arc != null && PairPlanSafe([arc], hazards)) options.Add(arc);
                        }
                }
            }
            else
            {
                float[] steps = band == 120 ? [6.4f, 6.52f, 6.6f]
                    : [6.65f, 6.75f, 6.9f, 7.05f, 7.2f, 7.35f, 7.5f, budget - 0.1f];
                int count = (int)MathF.Ceiling(steps.Max() * 6 / ShortFloor * 360 / MathF.PI) + 3;
                foreach (float open in new[] { -6f, -5f, -4f, -3f, -2f, 0f, 2f, 3f, 4f, 5f, 6f })
                {
                    float start = Angle(towers[runner]) + open * MathF.PI / 180;
                    var radii = ShortCorridorRadii(start, count, hazards);
                    void AddShort(Plan p)
                    {
                        if (p != null && Distance(towers[runner], p.Points[0]) <= 2.9f
                            && HasCorridorBends(p, hazards) && PairPlanSafe([p], hazards)) options.Add(p);
                    }
                    foreach (float step in steps) AddShort(SpaceByPathLength(start, band, step, radii));
                    if (band == 150)
                    {
                        foreach (float spacing in new[] { 6.35f, 6.45f, 6.55f, 6.65f, 6.75f, 6.85f, 6.95f, 7.05f })
                            AddShort(ShortDetour(start, band, radii, 0, spacing, 0));
                    }
                }
            }
            return options.Where(p => p.PointIndices.Zip(p.PointIndices.Skip(1), (a, b) => a < b).All(x => x)).ToArray();
        }
        var first = ReferenceOptions(0, firstSpeed);
        var second = ReferenceOptions(1, secondSpeed);
        if (first.Length == 0 || second.Length == 0) return null;

        Plan[] bestPair = null;
        float firstLimit = NormalizePlanningSpeed(firstSpeed) * MeteorIntervalSeconds * MovementBudgetRatio;
        float secondLimit = NormalizePlanningSpeed(secondSpeed) * MeteorIntervalSeconds * MovementBudgetRatio;
        var firstPenalties = first.Select(p => ReferenceRoutePenalty(p, towers[0], towerTargets[0],
            hazards, firstSpeed, firstLimit)).ToArray();
        var secondPenalties = second.Select(p => ReferenceRoutePenalty(p, towers[1], towerTargets[1],
            hazards, secondSpeed, secondLimit)).ToArray();
        // Account for a short opening window and PR's stop tolerance at the
        // two seams where the other player's last drop approaches our first.
        static Vector3 EarlyDrop(Vector3 tower, Plan p, float speed)
        {
            float d = Distance(tower, p.Points[0]);
            return Vector3.Lerp(tower, p.Points[0], Math.Min(1, speed * 0.2f / Math.Max(0.01f, d)));
        }
        // Reject infeasible pairs before comparing smoothness or route length.
        // Keep a ranked fallback only if no fully runnable pair is available.
        static bool Fits(Plan p, Vector3 tower, Vector3 end, Hazard[] zones, float speed)
        {
            if (Distance(p.Points[0], tower) > 2.9f || !PairPlanSafe([p], zones)
                || OpeningSpacingPenalty(p, tower, speed) > 0
                || Distance(p.Points[6], end) - TowerEntryRadius + TowerTransferReserveMeters > speed * TowerTransferWindowSeconds)
                return false;
            for (int i = 1; i < 7; i++)
            {
                float length = 0;
                for (int j = p.PointIndices[i - 1]; j < p.PointIndices[i]; j++)
                    length += Distance(p.Path[j], p.Path[j + 1]);
                if (length > speed * MeteorIntervalSeconds) return false;
            }
            return true;
        }
        var firstFits = first.Select(p => Fits(p, towers[0], towerTargets[0], hazards, firstSpeed)).ToArray();
        var secondFits = second.Select(p => Fits(p, towers[1], towerTargets[1], hazards, secondSpeed)).ToArray();
        bool foundFeasible = false;
        var firstDrops = first.Select(p => EarlyDrop(towers[0], p, firstSpeed)).ToArray();
        var secondDrops = second.Select(p => EarlyDrop(towers[1], p, secondSpeed)).ToArray();
        for (int firstIndex = 0; firstIndex < first.Length; firstIndex++)
            for (int secondIndex = 0; secondIndex < second.Length; secondIndex++)
            {
                var p = first[firstIndex];
                var q = second[secondIndex];
                double score = firstPenalties[firstIndex] + secondPenalties[secondIndex] + p.Length + q.Length;
                bool feasible = firstFits[firstIndex] && secondFits[secondIndex];
                if ((foundFeasible && !feasible) || (feasible == foundFeasible && score >= bestScore)) continue;
                float seam = Math.Min(Distance(firstDrops[firstIndex], q.Points[6]),
                    Distance(secondDrops[secondIndex], p.Points[6]));
                feasible &= seam >= MeteorMinimumSeparation;
                score += 30000 * Math.Max(0, MeteorMinimumSeparation + 0.23f - seam);
                foreach (var a in p.Points)
                    foreach (var b in q.Points)
                    {
                        float distance = Distance(a, b);
                        feasible &= distance >= MeteorMinimumSeparation;
                        score += 30000 * Math.Max(0, MeteorMinimumSeparation + 0.22f - distance);
                        if (distance < MeteorMinimumSeparation)
                            score += 50000 + (MeteorMinimumSeparation - distance) * 10000;
                    }
                if (feasible && (!foundFeasible || score < bestScore))
                    feasible = CanEnter(p, 0, firstSpeed) && CanEnter(q, 1, secondSpeed);
                if (!double.IsFinite(score) || (foundFeasible && !feasible)
                    || (feasible == foundFeasible && score >= bestScore)) continue;
                foundFeasible = feasible;
                bestScore = score;
                bestPair = [p, q];
            }
        return bestPair;
    }

    private static float OpeningSpacingPenalty(Plan plan, Vector3 tower, float speed)
    {
        float reach = NormalizePlanningSpeed(speed) * 0.2f;
        var first = Vector3.Lerp(tower, plan.Points[0], Math.Min(1f, reach / Math.Max(0.01f, Distance(tower, plan.Points[0]))));
        return 30000 * Math.Max(0, MeteorMinimumSeparation + 0.26f - Distance(first, plan.Points[1]));
    }

    private static double ReferenceRoutePenalty(Plan plan, Vector3 startTower, Vector3 targetTower,
        Hazard[] hazards, float speed, float movementLimit)
    {
        double score = OpeningSpacingPenalty(plan, startTower, speed) + 1200 * CorridorGap(plan, hazards);
        if (plan.Degrees == 120)
            score += 1000 * plan.Points.Count(p =>
                hazards.All(h => Distance(p, h.Center) > h.Radius + Margin + 0.10f));
        float openingDistance = Distance(plan.Points[0], startTower);
        if (openingDistance > 2.9f) score += 2000 + (openingDistance - 2.9f) * 1000;
        score += openingDistance * 10;
        if (openingDistance > 1.7f) score += (openingDistance - 1.7f) * 3000;

        for (int i = 0; i < plan.Points.Length; i++)
        {
            if (!Safe(plan.Points[i], hazards)) score += 1000000;
            for (int j = 0; j < i; j++)
            {
                float distance = Distance(plan.Points[i], plan.Points[j]);
                if (distance < MeteorMinimumSeparation)
                    score += 50000 + (MeteorMinimumSeparation - distance) * 10000;
            }
        }
        for (int i = 1; i < plan.Path.Length; i++)
            if (!SegmentSafe(plan.Path[i - 1], plan.Path[i], hazards)) score += 1000000;

        float physicalLimit = NormalizePlanningSpeed(speed) * MeteorIntervalSeconds;
        for (int leg = 1; leg < plan.Points.Length; leg++)
        {
            float routeLength = 0;
            for (int i = plan.PointIndices[leg - 1] + 1; i <= plan.PointIndices[leg]; i++)
                routeLength += Distance(plan.Path[i - 1], plan.Path[i]);
            float spacing = Distance(plan.Points[leg - 1], plan.Points[leg]);
            score += 30000 * Math.Max(0, MeteorMinimumSeparation + 0.26f - spacing);
            // Prefer short legs that also fit the dispatch reserve.
            if (plan.Degrees < 180)
            {
                float lag = Math.Max(0, routeLength - NormalizePlanningSpeed(speed)
                    * (MeteorIntervalSeconds - NetworkReserveSeconds));
                score += 300 * lag + 8000 * Math.Max(0, MeteorMinimumSeparation + 0.25f + lag - spacing);
            }
            if (routeLength > movementLimit) score += 100 + (routeLength - movementLimit) * 250;
            if (routeLength > physicalLimit + 0.001f) score += 100000 + (routeLength - physicalLimit) * 2000;
        }

        float terminalDistance = Distance(plan.Points[6], targetTower);
        if (terminalDistance > TerminalPointMaxDistance)
            score += 1000 + (terminalDistance - TerminalPointMaxDistance) * 500;
        // Straight distance is only a ranking hint. The selected pair must also
        // pass the live-hazard entry check before it is considered feasible.
        score += terminalDistance * 8;
        // Keep the constant-radius arc when it also meets the handoff budget.
        var center = new Vector3(100, 0, 100);
        float midRadius = Distance(plan.Points[3], center);
        if (plan.Degrees >= 180 && plan.Path.Any(p => Math.Abs(Distance(p, center) - midRadius) > 0.1f))
            score += 1600;
        float excess = terminalDistance + TowerTransferReserveMeters
            - NormalizePlanningSpeed(speed) * TowerTransferWindowSeconds;
        if (excess > 0) score += 10000 + excess * 1000;
        return score;
    }

    private static bool PairPlanSafe(Plan[] pair, Hazard[] hazards)
    {
        var points = pair.SelectMany(p => p.Points).ToArray();
        for (int i = 0; i < points.Length; i++)
        {
            if (!Safe(points[i], hazards)) return false;
            for (int j = 0; j < i; j++)
                if (Distance(points[i], points[j]) < MeteorMinimumSeparation) return false;
        }
        foreach (var plan in pair)
        {
            for (int i = 0; i < plan.Path.Length; i++)
            {
                if (!Safe(plan.Path[i], hazards)) return false;
                if (i > 0 && !SegmentSafe(plan.Path[i - 1], plan.Path[i], hazards)) return false;
            }
        }
        return true;
    }

    private static bool TowerEntryFits(Vector3 last, Vector3 target, Hazard[] hazards, float speed)
    {
        float budget = NormalizePlanningSpeed(speed) * (TowerTransferWindowSeconds - NetworkReserveSeconds)
            - TowerTransferReserveMeters;
        if (Distance(last, target) - TowerEntryRadius > budget) return false;
        return TryBuildSafeRoute(last, target, hazards, out var route, TowerEntryRadius)
            && PolylineLength(last, route) <= budget;
    }

    private static bool TerminalTransferFits(Plan plan, Vector3 target, Hazard[] hazards, float speed) =>
        plan?.Points?.Length == 7 && Distance(plan.Points[6], target) <= TerminalPointMaxDistance
        && TowerEntryFits(plan.Points[6], target, hazards, speed);

    private static float Angle(Vector3 p) => MathF.Atan2(p.X - 100, 100 - p.Z);
    private static float Wrap(float a) => (a % MathF.Tau + MathF.Tau) % MathF.Tau;
    private static Vector3 Point(float r, float angle) => new(100 + r * MathF.Sin(angle), 0, 100 - r * MathF.Cos(angle));
    private static bool Safe(Vector3 p, Hazard[] hazards) => Distance(p, new(100, 0, 100)) <= Boundary && hazards.All(h => Distance(p, h.Center) >= h.Radius + Margin);
    private static bool SegmentSafe(Vector3 a, Vector3 b, Hazard[] hazards)
    {
        // The playable P2 arena is a convex circle. Both endpoints inside the
        // conservative boundary means every point along the straight movement
        // command remains inside as well.
        if (Distance(a, new(100, 0, 100)) > Boundary || Distance(b, new(100, 0, 100)) > Boundary)
            return false;
        var v = new Vector2(b.X - a.X, b.Z - a.Z);
        foreach (var h in hazards)
        {
            var c = new Vector2(h.Center.X - a.X, h.Center.Z - a.Z);
            var t = v.LengthSquared() < 1e-8f ? 0 : Math.Clamp(Vector2.Dot(c, v) / v.LengthSquared(), 0, 1);
            if ((c - t * v).Length() < h.Radius + Margin) return false;
        }
        return true;
    }

    private static int TowerSlot(Vector3 p)
    {
        float angle = Wrap(Angle(p));
        if (Distance(p, new(100, 0, 100)) > 7)
            return ((int)MathF.Round(angle / (MathF.PI / 6)) + 1) % 12;
        int diagonal = (int)MathF.Round((angle - MathF.PI / 4) / (MathF.PI / 2));
        return 12 + ((diagonal % 4 + 4) % 4);
    }

    // Choose one radius for the whole clockwise sweep. For each expanded ice/fire
    // circle the outer radial intersection is largest on the ray nearest its centre.
    private static Plan CircularArc(float start, float spanDegrees, float band, Hazard[] hazards,
        float? legBudget)
    {
        const float radians = MathF.PI / 180f;
        float sweep = spanDegrees * radians;
        float maxLength = legBudget.HasValue ? legBudget.Value * 6f : float.PositiveInfinity;
        sweep = Math.Min(sweep, maxLength / CorridorFloor);
        float radius = CorridorFloor;
        foreach (var h in hazards)
        {
            float offset = Wrap(Angle(h.Center) - start);
            float nearest = offset <= sweep ? 0f : Math.Min(offset - sweep, MathF.Tau - offset);
            float distance = Distance(h.Center, new Vector3(100, 0, 100));
            float projection = distance * MathF.Cos(nearest);
            float clearance = h.Radius + Margin;
            float disc = clearance * clearance - (distance * distance - projection * projection);
            if (disc >= 0f)
                radius = Math.Max(radius, projection + MathF.Sqrt(disc) + 0.08f);
        }

        // Keep the existing fence margin even after converting back to world coordinates.
        // Truncate speed-based candidates by arc length, never by the end-to-end chord.
        radius = Math.Min(radius, Boundary - 0.001f);
        sweep = Math.Min(sweep, maxLength / radius);
        if (!float.IsFinite(sweep) || sweep <= 0) return null;

        // Each of the six legs has the same angle and ends exactly on a PR waypoint.
        int perLeg = CorridorStride * Math.Max(1, (int)MathF.Ceiling(sweep / (6f * 2f * radians)));
        var path = new Vector3[6 * perLeg + 1];
        for (int i = 0; i < path.Length; i++)
        {
            path[i] = Point(radius, start + sweep * i / (path.Length - 1));
            if (i > 0 && i % CorridorStride == 0
                && !SegmentSafe(path[i - CorridorStride], path[i], hazards)) return null;
        }
        var indices = new int[7];
        var points = new Vector3[7];
        for (int i = 0; i < points.Length; i++)
        {
            indices[i] = i * perLeg;
            points[i] = path[indices[i]];
        }
        return new Plan(points, band, radius * sweep, path, indices);
    }

    private static List<Plan> Candidates(Vector3 ownTower, Vector3 otherTower,
        Hazard[] hazards, float openingOffset, float endingMargin, float speed,
        Vector3? towerTarget = null, int? forcedAngle = null, float? legBudget = null)
    {
        float startAngle = Angle(ownTower);
        var finalTower = towerTarget ?? SecondTowerForStart(ownTower);
        // The two starts determine the strategy. Karlin's end tower is a separate goal.
        float target = forcedAngle ?? PartnerStartAngleBand(ownTower, otherTower);
        // Six ARR movement windows must fit the configured role speed. Keep
        // headroom for turning and PR path-following, with every drop interval
        // at least 6m to avoid meteor chain explosions.
        float maxStep = NormalizePlanningSpeed(speed) * MeteorIntervalSeconds * MovementBudgetRatio;
        float targetStep = TargetMeteorStep(target, maxStep);
        float towerArc = Wrap(Angle(finalTower) - startAngle) * 180f / MathF.PI;
        float towerSpan = Math.Max(1, towerArc - endingMargin - openingOffset);
        // Short sides also try a compact distribution to protect the other runner's opening.
        float[] spans = target <= 150
            ? [Math.Min(towerSpan, Math.Max(1, targetStep * 6f / Boundary * 180f / MathF.PI - openingOffset)),
               towerSpan]
            : [towerSpan];
        if (legBudget.HasValue)
        {
            // Use the actual curved path length, not the start-to-tower chord.
            float maxSpan = legBudget.Value * 6f / (target < 180 ? ShortFloor : CorridorFloor) * 180f / MathF.PI + 1;
            var candidate = BuildCorridor(Math.Min(towerSpan, maxSpan));
            return candidate == null ? [] : [candidate];
        }
        return spans.Distinct().Select(BuildCorridor).Where(plan => plan != null).ToList();

        Plan BuildCorridor(float span)
        {
            // Select per runner, including the 240° partner of a 120° runner.
            // 180° and wider only return a safe constant-radius circle.
            if (target >= 180f)
            {
                return CircularArc(startAngle + openingOffset * MathF.PI / 180f,
                    span, target, hazards, legBudget);
            }
            var points = new Vector3[7];
            var path = new List<Vector3>();
            var pointIndices = new int[7];
            float start = startAngle + openingOffset * MathF.PI / 180;
            int samples = (int)MathF.Floor(span * 2) + 1;
            var radii = ShortCorridorRadii(start, samples, hazards);
            for (int i = 0; i < samples; i++)
                path.Add(Point(radii[i], start + i * MathF.PI / 360));
            // First drop offsets are chosen jointly, leaving space for the other
            // runner's final drop. These are intended positions, not observed snapshots.
            var cumulative = new List<float> { 0 };
            for (int i = 1; i < path.Count; i++)
            {
                float lengthAtSample = cumulative[^1] + Distance(path[i - 1], path[i]);
                if (legBudget.HasValue && lengthAtSample > 6 * legBudget.Value)
                {
                    path.RemoveRange(i, path.Count - i);
                    break;
                }
                cumulative.Add(lengthAtSample);
            }
            // Seven drops divide this tower-specific safe arc into six movement intervals.
            // Short tower gaps naturally yield shorter intervals for the pause patterns.
            float length = cumulative[^1];
            for (int i = 0; i < 7; i++)
            {
                int index = cumulative.FindIndex(d => d >= length * i / 6f);
                if (index < 0) index = path.Count - 1;
                pointIndices[i] = index;
                points[i] = path[index];
            }
            points[0] = path[0];
            // Keep candidates until pair-level safety and cadence checks rank them.
            var corridor = new Plan(points, target, length, path.ToArray(), pointIndices);
            return HasCorridorBends(corridor, hazards) ? corridor : null;
        }
    }

    public static bool TryPlanPair(Vector3[] startTowers, Hazard[] hazards, out Plan[] result,
        int? manualFirstAngle = null, float firstSpeed = 6f, float secondSpeed = 6f,
        Vector3? firstFinalTower = null, Vector3? secondFinalTower = null)
    {
        result = Array.Empty<Plan>();
        if (startTowers.Length != 2 || hazards.Length != 8) return false;
        // First drops stay within the 3m tower footprint. The two runners can use
        // different edges of their towers; they must not share a fixed first offset.
        var openings = new[] { -8f, -6f, -4f, -2f, 0f, 2f, 4f, 6f, 8f };
        // Signed margins allow the final drop to sit just before or just beyond
        // the tower. The hard terminal-distance gate keeps either choice close.
        var endings = Enumerable.Range(-3, 7).Select(i => i * 8f).ToArray();
        Vector3 finalTower0 = firstFinalTower ?? SecondTowerForStart(startTowers[0]);
        Vector3 finalTower1 = secondFinalTower ?? SecondTowerForStart(startTowers[1]);
        int? firstAngle = manualFirstAngle ?? (int)PartnerStartAngleBand(startTowers[0], startTowers[1]);
        int? secondAngle = manualFirstAngle.HasValue
            ? 360 - manualFirstAngle.Value
            : (int)PartnerStartAngleBand(startTowers[1], startTowers[0]);
        IEnumerable<Plan> Options(int runner, int? angle, float speed, Vector3? tower)
        {
            Vector3 start = startTowers[runner];
            if (angle != 120)
                return openings.SelectMany(open => endings.SelectMany(end => Candidates(
                    start, startTowers[1 - runner], hazards, open, end, speed, tower, angle)));
            // Skip the strict search only when the entire 120° candidate
            // sector is outside the 8 m terminal circle. The timed entry
            // check in the reference planner still runs on the actual route.
            Vector3 target = tower ?? SecondTowerForStart(start);
            float offset = Wrap(Angle(target) - Angle(start));
            float gap = Math.Min(offset - ContourEndTicks * MathF.PI / 360,
                MathF.Tau - offset - ContourLeadDegrees * MathF.PI / 180);
            if (gap > 0 && Distance(target, new(100, 0, 100)) * MathF.Sin(Math.Min(gap, MathF.PI / 2))
                > TerminalPointMaxDistance) return Array.Empty<Plan>();
            return ContourRoutes120(start, hazards, speed);
        }
        var first = Options(0, firstAngle, firstSpeed, firstFinalTower)
            .Where(p => Distance(p.Points[0], startTowers[0]) <= 2.9f
                && OpeningSpacingPenalty(p, startTowers[0], firstSpeed) == 0
                && PairPlanSafe([p], hazards) && CadenceFits(p, firstSpeed)
                && TerminalTransferFits(p, finalTower0, hazards, firstSpeed)).ToArray();
        var second = Options(1, secondAngle, secondSpeed, secondFinalTower)
            .Where(p => Distance(p.Points[0], startTowers[1]) <= 2.9f
                && OpeningSpacingPenalty(p, startTowers[1], secondSpeed) == 0
                && PairPlanSafe([p], hazards) && CadenceFits(p, secondSpeed)
                && TerminalTransferFits(p, finalTower1, hazards, secondSpeed)).ToArray();
        if (first.Length == 0 || second.Length == 0) return false;
        float RouteCost(Plan plan, float speed, Vector3 startTower, Vector3? finalTower)
        {
            float cadencePenalty = 45 * CorridorGap(plan, hazards);
            if (plan.Degrees < 180)
                cadencePenalty += 150f * Math.Max(0, Distance(plan.Points[0], startTower) - 1.2f);
            float maxStep = NormalizePlanningSpeed(speed)
                * MeteorIntervalSeconds * MovementBudgetRatio;
            float targetStep = TargetMeteorStep(plan.Degrees, maxStep);
            for (int i = 1; i < 7; i++)
            {
                float step = Distance(plan.Points[i - 1], plan.Points[i]);
                float legLength = 0;
                for (int k = plan.PointIndices[i - 1] + 1; k <= plan.PointIndices[i]; k++)
                    legLength += Distance(plan.Path[k - 1], plan.Path[k]);
                cadencePenalty += MathF.Abs(step - targetStep);
                if (plan.Degrees < 180)
                {
                    float lag = Math.Max(0, legLength - NormalizePlanningSpeed(speed)
                        * (MeteorIntervalSeconds - NetworkReserveSeconds));
                    cadencePenalty += 35 * lag + 500 * Math.Max(0, MeteorMinimumSeparation + 0.25f + lag - step);
                }
                if (step < MeteorMinimumSeparation) cadencePenalty += 10000f + (MeteorMinimumSeparation - step) * 100f;
                // Hard physical time is separate from the preferred movement
                // budget: no tower benefit can justify an
                // impossible leg at the configured role speed.
                float physicalLimit = NormalizePlanningSpeed(speed) * MeteorIntervalSeconds;
                if (legLength > physicalLimit) cadencePenalty += 1000f + (legLength - physicalLimit) * 1000f;
                else if (legLength > maxStep) cadencePenalty += (legLength - maxStep) * 4f;
            }
            Vector3 endTower = finalTower ?? SecondTowerForStart(startTower);
            float remainingArc = Wrap(Angle(endTower) - Angle(plan.Points[6]));
            // A slight overshoot may be corrected backwards; a full lap
            // is never an acceptable interpretation of the final leg.
            remainingArc = Math.Min(remainingArc, MathF.Tau - remainingArc);
            float remainingDistance = Math.Max(Distance(plan.Points[6], endTower), remainingArc * 19f);
            cadencePenalty += remainingDistance * 8f;
            float transferBudget = NormalizePlanningSpeed(speed) * TowerTransferWindowSeconds;
            if (remainingDistance > transferBudget)
                cadencePenalty += 200f + (remainingDistance - transferBudget) * 40f;
            return cadencePenalty;
        }
        var firstCosts = first.ToDictionary(p => p, p => RouteCost(p, firstSpeed, startTowers[0], firstFinalTower));
        var secondCosts = second.ToDictionary(p => p, p => RouteCost(p, secondSpeed, startTowers[1], secondFinalTower));
        float best = float.NegativeInfinity;
        foreach (var p in first)
            foreach (var q in second)
            {
                var dots = p.Points.Concat(q.Points).ToArray();
                float minDistance = float.PositiveInfinity;
                int safeCount = 0;
                for (int i = 0; i < dots.Length; i++)
                {
                    if (Safe(dots[i], hazards)) safeCount++;
                    for (int j = 0; j < i; j++) minDistance = Math.Min(minDistance, Distance(dots[i], dots[j]));
                }
                if (safeCount != dots.Length || minDistance < MeteorMinimumSeparation) continue;
                // Pick the pair that maximizes mutual comet separation; safe dots
                // take precedence, with every angle case retaining a fallback plan.
                float cadencePenalty = firstCosts[p] + secondCosts[q];
                float score = safeCount * 1000f
                    + (minDistance >= MeteorMinimumSeparation ? 10000f : -10000f)
                    + minDistance * 10f - cadencePenalty;
                if (score <= best) continue;
                best = score;
                result = [p, q];
            }
        return result.Length == 2;
    }

}
