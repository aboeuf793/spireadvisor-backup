using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace STS2_MCP;

public static partial class McpMod
{
    // The old advisor mod stays disabled. Its game-side encoder is loaded as a
    // library only, so the mod initializer, HUD and auto-play are not started.
    // This export is intentionally solo-only until its local-seat/visibility
    // semantics have been validated in multiplayer. Solo decisions use the
    // original scanner/encoder, including routes, rewards, events and shops.
    private static object? _advisorFrames;
    private static object? _advisorScanner;
    private static Type? _advisorLabels;
    private static Assembly? _advisorAssembly;
    private static Harmony? _advisorSelectionHarmony;
    private static bool _advisorSelectionCaptureInstalled;
    private static ulong _advisorHash;
    private static int _advisorEpisode = -1;
    private static int _advisorStep;

    private static void HandleGetSpireAdvisorObservation(HttpListenerRequest request, HttpListenerResponse response)
    {
        try
        {
            int? resetFlags = null;
            string? rawFlags = request.QueryString["reset_flags"];
            if (rawFlags != null)
            {
                if (!int.TryParse(rawFlags, out int parsed) || parsed <= 0)
                {
                    SendError(response, 400, "Invalid reset_flags.");
                    return;
                }
                resetFlags = parsed;
            }
            var state = RunOnMainThread(() => BuildSpireAdvisorObservation(resetFlags)).GetAwaiter().GetResult();
            SendJson(response, state);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[STS2 MCP] SpireAdvisor OBS export: {ex}");
            SendJson(response, new Dictionary<string, object?>
            {
                ["status"] = "unavailable",
                ["reason"] = "Original observation encoder failed; model advice is paused.",
            });
        }
    }

    private static Dictionary<string, object?> BuildSpireAdvisorObservation(int? resetFlags)
    {
        var run = RunManager.Instance?.DebugOnlyGetState();
        if (run == null)
            return ObsUnavailable("no_run", "No active run.");
        if (run.Players.Count != 1 || IsMultiplayerRun())
            return ObsUnavailable("multiplayer_unvalidated", "Original OBS encoder is not validated for local-only multiplayer advice.");
        EnsureAdvisorEncoder();
        if (resetFlags.HasValue)
            _advisorFrames!.GetType().GetMethod("SetResetFlags")!.Invoke(_advisorFrames, new object[] { resetFlags.Value });
        object scan = _advisorScanner!.GetType().GetMethod("Scan")!.Invoke(_advisorScanner, null)!;
        string scanState = scan.GetType().GetField("State")!.GetValue(scan)!.ToString()!;
        if (scanState != "Ask")
        {
            string note = (string?)scan.GetType().GetField("Note")!.GetValue(scan) ?? "";
            bool contextAttached = _advisorScanner.GetType().GetProperty("Context")!.GetValue(_advisorScanner) != null;
            int scannerEpisode = (int)_advisorScanner.GetType().GetProperty("Episode")!.GetValue(_advisorScanner)!;
            return new Dictionary<string, object?>
            {
                ["status"] = "no_decision",
                ["reason"] = "Original advisor scanner is not at a model decision point.",
                ["scanner_state"] = scanState,
                ["scanner_note"] = note,
                ["scanner_context_attached"] = contextAttached,
                ["scanner_episode"] = scannerEpisode,
                ["run_present_after_scan"] = RunManager.Instance?.DebugOnlyGetState() != null,
                ["nrun_present"] = NRun.Instance != null,
                ["same_load_context"] = ReferenceEquals(
                    AssemblyLoadContext.GetLoadContext(_advisorScanner.GetType().Assembly),
                    AssemblyLoadContext.GetLoadContext(typeof(McpMod).Assembly)),
            };
        }

        object decision = scan.GetType().GetField("Decision")!.GetValue(scan)!;
        string decisionKind = decision.GetType().GetField("Kind")!.GetValue(decision)!.ToString()!;
        if (decisionKind is not ("Map" or "Combat" or "CardSelect" or "Reward" or "CardReward" or
            "Event" or "Shop" or "Rest" or "Treasure" or "Confirm" or "Bundle" or "Crystal") ||
            decisionKind == "Combat" && !CombatManager.Instance.IsInProgress)
            return ObsUnavailable("unsupported_decision", "The original advisor scanner returned an unsupported decision kind.");
        var actions = (IList)decision.GetType().GetField("Actions")!.GetValue(decision)!;
        if (actions.Count < 2)
            return ObsUnavailable("no_decision", "There are fewer than two legal actions.");

        int episode = (int)_advisorScanner.GetType().GetProperty("Episode")!.GetValue(_advisorScanner)!;
        if (_advisorEpisode != episode)
        {
            _advisorEpisode = episode;
            _advisorStep = 0;
            _advisorHash = 0;
        }

        byte[] frame = (byte[])_advisorFrames!.GetType().GetMethod("Encode")!
            .Invoke(_advisorFrames, new object[] { decision, episode, _advisorStep, 0 })!;
        ulong hash = (ulong)_advisorFrames.GetType().GetMethod("ContentHash")!
            .Invoke(null, new object[] { frame })!;
        if (hash != _advisorHash)
        {
            _advisorHash = hash;
            _advisorStep++;
            frame = (byte[])_advisorFrames.GetType().GetMethod("Encode")!
                .Invoke(_advisorFrames, new object[] { decision, episode, _advisorStep, 0 })!;
        }
        if (frame.Length is < 128 or > 2_000_000)
            return ObsUnavailable("invalid_frame", "OBS frame length is outside the expected range.");

        MethodInfo labelOf = _advisorLabels!.GetMethod("Of")!;
        var labels = new List<string>(actions.Count);
        for (int i = 0; i < actions.Count; i++)
        {
            string label = (string)labelOf.Invoke(null, new object[] { decision, i })!;
            if (decisionKind == "Combat" && !TryLocateSameNameTarget(actions[i]!, ref label))
                return ObsUnavailable("ambiguous_target", "Cannot locate same-name enemies on screen; target advice is paused until their positions are stable.");
            labels.Add(label);
        }

        return new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["mode"] = "singleplayer",
            ["decision_kind"] = decisionKind,
            ["episode"] = episode,
            ["step"] = _advisorStep,
            ["reset_flags"] = _advisorFrames.GetType().GetProperty("CurrentResetFlags")!.GetValue(_advisorFrames),
            ["frame_base64"] = Convert.ToBase64String(frame),
            ["labels"] = labels,
        };
    }

    private static bool TryLocateSameNameTarget(object action, ref string label)
    {
        object target = action.GetType().GetField("Target")!.GetValue(action)!;
        Type targetType = target.GetType();
        if ((bool)targetType.GetProperty("IsNone")!.GetValue(target)!)
            return true;
        Creature creature = (Creature)targetType.GetProperty("Creature")!.GetValue(target)!;
        if (creature.IsPlayer)
            return true;

        var combat = CombatManager.Instance.DebugOnlyGetState();
        if (combat == null)
            return false;
        Creature[] matching = combat.Enemies.Where(c => c.IsAlive && c.Name == creature.Name).ToArray();
        if (combat.Enemies.Count(c => c.Name == creature.Name) > 1)
        {
            // The original label uses an internal same-name #ordinal. Replace it
            // with a visual identifier; dead enemies can shift that ordinal.
            int hash = label.LastIndexOf(" #", StringComparison.Ordinal);
            if (hash >= 0 && int.TryParse(label[(hash + 2)..], out _))
                label = label[..hash];
        }
        if (matching.Length <= 1)
            return true;

        NCombatRoom? room = NCombatRoom.Instance;
        if (room == null || !GodotObject.IsInstanceValid(room))
            return false;
        var positions = new List<(Creature Enemy, float X)>(matching.Length);
        foreach (Creature enemy in matching)
        {
            var node = room.GetCreatureNode(enemy);
            Control? hitbox = node?.Hitbox;
            if (hitbox == null || !GodotObject.IsInstanceValid(hitbox) || !hitbox.IsVisibleInTree())
                return false;
            float x = hitbox.GlobalPosition.X + hitbox.Size.X / 2f;
            if (!float.IsFinite(x))
                return false;
            positions.Add((enemy, x));
        }
        positions.Sort((a, b) => a.X.CompareTo(b.X));
        for (int i = 1; i < positions.Count; i++)
            if (positions[i].X - positions[i - 1].X < 12f)
                return false; // Overlapping X positions cannot be called left/right safely.
        int rank = positions.FindIndex(p => ReferenceEquals(p.Enemy, creature));
        if (rank < 0)
            return false;
        label += $"〔同名怪中左起第{rank + 1}只 · {creature.CurrentHp}/{creature.MaxHp}血 · {creature.Block}格挡〕";
        return true;
    }

    private static void EnsureAdvisorEncoder()
    {
        if (_advisorFrames != null && _advisorScanner != null)
            return;

        Assembly assembly = LoadAdvisorAssembly();
        InstallAdvisorSelectionCapture(assembly);
        string modsDir = Path.GetDirectoryName(typeof(McpMod).Assembly.Location)
            ?? throw new InvalidOperationException("Cannot locate STS2 mods directory.");
        string vocabDir = Path.Combine(modsDir, "SpireAdvisor", "vocab");
        if (!File.Exists(Path.Combine(vocabDir, "vocab.json")))
            throw new FileNotFoundException("Disabled SpireAdvisor vocabulary files are missing.");
        Type frameType = assembly.GetType("SpireAdvisor.Advisor.FrameSource", true)!;
        Type scannerType = assembly.GetType("SpireAdvisor.Decisions.Scanner", true)!;
        _advisorLabels = assembly.GetType("SpireAdvisor.Decisions.Labels", true)!;
        MethodInfo scanMethod = scannerType.GetMethod("Scan")
            ?? throw new MissingMethodException(scannerType.FullName, "Scan");
        MethodInfo? scannerRunGetter = PatchProcessor.GetOriginalInstructions(scanMethod)
            .Select(i => i.operand).OfType<MethodInfo>()
            .FirstOrDefault(m => m.Name == "get_Instance" && m.DeclaringType?.FullName == typeof(RunManager).FullName);
        if (!ReferenceEquals(scannerRunGetter?.DeclaringType, typeof(RunManager)))
            throw new InvalidOperationException("Advisor scanner and STS2 MCP do not share the game's RunManager type.");
        _advisorFrames = Activator.CreateInstance(frameType, vocabDir, "0.114.0")!;
        _advisorScanner = Activator.CreateInstance(scannerType, _advisorFrames)!;
    }

    private static void TryInitializeSpireAdvisorBridge()
    {
        try
        {
            InstallAdvisorSelectionCapture(LoadAdvisorAssembly());
            GD.Print("[STS2 MCP] SpireAdvisor read-only selection capture initialized.");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"[STS2 MCP] SpireAdvisor read-only scanner unavailable: {ex}");
        }
    }

    private static Assembly LoadAdvisorAssembly()
    {
        if (_advisorAssembly != null)
            return _advisorAssembly;

        string modsDir = Path.GetDirectoryName(typeof(McpMod).Assembly.Location)
            ?? throw new InvalidOperationException("Cannot locate STS2 mods directory.");
        string assemblyPath = Path.Combine(modsDir, "SpireAdvisor", "SpireAdvisor.dll");
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException("Disabled SpireAdvisor encoder assembly is missing.");

        // Load the disabled advisor into the bridge's context so both assemblies
        // share the same game types and RunManager.Instance. Its mod initializer
        // is never called, so its HUD and game control remain disabled.
        AssemblyLoadContext bridgeContext = AssemblyLoadContext.GetLoadContext(typeof(McpMod).Assembly)
            ?? throw new InvalidOperationException("Cannot locate the STS2 MCP assembly load context.");
        _advisorAssembly = bridgeContext.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        return _advisorAssembly;
    }

    private static void InstallAdvisorSelectionCapture(Assembly assembly)
    {
        if (_advisorSelectionCaptureInstalled)
            return;

        Type captureType = assembly.GetType("SpireAdvisor.Game.SelectionCapture", true)!;
        MethodInfo install = captureType.GetMethod("Install", BindingFlags.Public | BindingFlags.Static)
            ?? throw new MissingMethodException(captureType.FullName, "Install");
        _advisorSelectionHarmony = new Harmony("com.spireadvisor.readonly.selection");
        install.Invoke(null, new object[] { _advisorSelectionHarmony });
        _advisorSelectionCaptureInstalled = true;
        int patchCount = (int)(captureType.GetProperty("PatchCount", BindingFlags.Public | BindingFlags.Static)
            ?.GetValue(null) ?? 0);
        if (patchCount < 15)
            GD.PrintErr($"[STS2 MCP] Only {patchCount}/15 read-only card-selection captures were installed.");
    }

    private static Dictionary<string, object?> ObsUnavailable(string status, string reason) => new()
    {
        ["status"] = status,
        ["reason"] = reason,
    };
}
