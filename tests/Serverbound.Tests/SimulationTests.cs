using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using Serverbound;
using Serverbound.Compatibility;
using HarmonyLib;
using UnityEngine;

internal static class SimulationTests
{
    private const string Core = "org.serverbound.valheim.Core";
    private const string ForkVcp = "org.serverbound.valheim.VcpObjectPassPatch";
    private static readonly BindingFlags Flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static Assembly fork = null!, vpo = null!, vcp = null!, impact = null!;
    private static Type simulation = null!, skills = null!;
    private static readonly List<string> errors = new List<string>();
    private static readonly List<string> messages = new List<string>();
    private static int removals;

    internal static void Policy(Action<string, Action> test)
    {
        test("missing, mismatched and invalid skill snapshots are rejected", () =>
        {
            foreach (float f in new[] { float.NaN, float.NegativeInfinity, float.PositiveInfinity, -0.1f, 1.1f })
                Reject(() => SkillState.RequireFactor(1, f));
            Reject(() => SkillState.RequireFactor(0, 0.8f));
            Reject(() => SkillState.RequireFactor(2, 0.8f));
        });
        test("nearby skill selection chooses one closest player within the existing range", () =>
        {
            var players = new[] { Tuple.Create(8L, 900f), Tuple.Create(5L, 100f), Tuple.Create(2L, 100f), Tuple.Create(1L, 401f) };
            Check(SkillState.Closest(players, p => p.Item2, p => p.Item1, 20) == players[2], "range/tie");
            Check(SkillState.Closest(players, p => p.Item2, p => p.Item1, 5) == null, "out of range");
            Check(SkillState.Closest(Array.Empty<Tuple<long, float>>(), p => p.Item2, p => p.Item1, 20) == null, "empty");
        });
        test("build guard accepts any listed platform build and rejects unlisted builds", () =>
        {
            Assembly assembly = typeof(SimulationTests).Assembly;
            string actual;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (FileStream file = File.OpenRead(assembly.Location))
                actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            string other = new string('0', 64);
            Guard.Build(assembly, other, actual);
            Reject(() => Guard.Build(assembly, other));
        });
        test("placed containers go to a nearby ready player and stay there", () =>
        {
            const long server = 1, player = 2, other = 3;
            Func<long, long, bool, bool, bool, bool, long?> owner = (current, uid, anyPlayer, ownerInArea, inUse, ready) =>
                Serverbound.Features.Core.ZDOMan_ReleaseNearbyZDOS_Patch.ContainerOwner(current, uid, server, anyPlayer, ownerInArea, inUse, ready);
            Check(owner(server, player, true, false, false, true) == player, "server-owned container near a player stayed with the server");
            Check(owner(0, player, true, false, false, true) == player, "unowned container near a player was not handed over");
            Check(owner(0, server, true, false, false, true) == null, "server pass claimed a container a player is near");
            Check(owner(other, player, true, true, false, true) == null, "container taken from a player still nearby");
            Check(owner(other, player, true, false, false, true) == player, "container kept by a player who left");
            Check(owner(server, player, true, false, true, true) == null, "open container changed owner");
            Check(owner(server, player, true, false, false, false) == null, "container handed to a joining player");
            Check(owner(player, player, false, true, false, true) == 0, "container kept with no player nearby");
            Check(owner(server, server, false, false, false, true) == 0, "server kept a container with no player nearby");
        });
        test("game build guard warns once on unlisted builds unless strict", () =>
        {
            Assembly assembly = typeof(SimulationTests).Assembly;
            string other = new string('1', 64);
            var warnings = new List<string>();
            Action<string> before = CompatibilityInstaller.Warning;
            bool strict = Guard.StrictGameBuild;
            CompatibilityInstaller.Warning = warnings.Add;
            try
            {
                Guard.StrictGameBuild = false;
                Check(!Guard.GameBuild(assembly, other), "unlisted build reported as audited");
                Check(!Guard.GameBuild(assembly, other), "unlisted build reported as audited on repeat");
                Check(warnings.Count == 1 && warnings[0].Contains("StrictGameBuild is off"), string.Join("\n", warnings));
                Guard.StrictGameBuild = true;
                Reject(() => Guard.GameBuild(assembly, other));
                Check(warnings.Count == 1, "strict mode warned instead of rejecting");
            }
            finally
            {
                Guard.StrictGameBuild = strict;
                CompatibilityInstaller.Warning = before;
            }
        });
    }

    internal static void Run(string lab, Action<string, Action> test)
    {
        AccessTools.Method(typeof(BepInEx.Paths), "SetExecutablePath").Invoke(null, new object[]
        {
            typeof(SimulationTests).Assembly.Location, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/BepInEx"),
            Environment.GetEnvironmentVariable("SERVERBOUND_MANAGED_PATH")!, new[] { Path.Combine(lab, "BepInEx/core") }
        });
        string upstream = Environment.GetEnvironmentVariable("SERVERBOUND_VENDOR_PATH")
            ?? throw new Exception("Set SERVERBOUND_VENDOR_PATH to the locally obtained pinned Tune DLL directory.");
        fork = typeof(Plugin).Assembly;
        vpo = Assembly.LoadFrom(Directory.GetFiles(Path.Combine(lab, "BepInEx/plugins"), "ValheimPerformanceOptimizations.dll", SearchOption.AllDirectories).Single());
        vcp = Assembly.LoadFrom(Directory.GetFiles(Path.Combine(lab, "BepInEx/plugins"), "ValheimCommunityPatch.dll", SearchOption.AllDirectories).Single());
        impact = Assembly.LoadFrom(Directory.GetFiles(Path.Combine(lab, "BepInEx/plugins"), "ImpactfulSkills.dll", SearchOption.AllDirectories).Single());
        simulation = typeof(Plugin).Assembly.GetType("Serverbound.Compatibility.SimulationPatch", true)!;
        skills = typeof(Plugin).Assembly.GetType("Serverbound.Compatibility.OwnerSkillPatch", true)!;
        Policy(test);
        void Case(string name, Action action) => test("simulation " + name, () =>
        {
            Cleanup(); errors.Clear(); messages.Clear();
            CompatibilityInstaller.Install(_ => null, messages.Add, messages.Add, errors.Add);
            try { action(); } finally { Cleanup(); }
        });

        Case("server without Core leaves owner skills inactive", () =>
        {
            Call(skills, "Prepare", impact); Call(skills, "Verify");
            Check(!(bool)skills.GetProperty("Enabled", Flags)!.GetValue(null), "server bridge enabled without simulation");
            Check(!Harmony.GetAllPatchedMethods().SelectMany(m => Patches(m)).Any(p => p.owner == "org.serverbound.valheim.OwnerSkills"), "server bridge registered without simulation");
            Check(errors.Count == 0 && messages.Any(m => m.Contains("dedicated Core absent")), "missing simulation diagnostic");
        });
        Case("all Serverbound Core targets and transpilers apply to the headless game build", () =>
        {
            int count = 0;
            foreach (Type type in fork.GetType("Serverbound.Features.Core", true)!.GetNestedTypes(Flags)
                .Where(t => t.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0))
            { new Harmony(Core).PatchAll(type); count++; }
            Check(count >= 17 && (bool)Call(simulation, "CoreActive")!, "incomplete Core registration");
        });
        Case("raid transpilers rewrite the actual dedicated event and spawner IL", () =>
        {
            Plugin.logger = new BepInEx.Logging.ManualLogSource("offline Serverbound");
            MethodInfo eventTarget = AccessTools.Method(typeof(RandEventSystem), "FixedUpdate");
            var eventCodes = PatchProcessor.GetOriginalInstructions(eventTarget).ToList();
            MethodInfo eventRewrite = AccessTools.Method(typeof(Serverbound.Features.Core.RandEventSystem_FixedUpdate_Patch), "Transpiler");
            var rewritten = ((IEnumerable<CodeInstruction>)eventRewrite.Invoke(null, new object[] { eventCodes, eventTarget })).ToList();
            MethodInfo localArea = AccessTools.Method(typeof(RandEventSystem), "IsInsideRandomEventArea");
            Check(eventCodes.Any(c => c.Calls(localArea)) && !rewritten.Any(c => c.Calls(localArea)), "event retained local-player area dependency");
            MethodInfo spawnTarget = AccessTools.Method(typeof(SpawnSystem), "UpdateSpawning");
            MethodInfo spawnRewrite = AccessTools.Method(typeof(Serverbound.Features.Core).GetNestedType("SpawnSystem_UpdateSpawning_Patch", Flags), "Transpiler");
            var spawnCodes = (IEnumerable<CodeInstruction>)spawnRewrite.Invoke(null, new object[] { PatchProcessor.GetOriginalInstructions(spawnTarget), spawnTarget });
            Check(spawnCodes.Any(c => c.Calls(AccessTools.Method(typeof(Serverbound.Features.Core), "GetCurrentSpawners"))), "spawner retained local-player dependency");
        });
        if (vpo.GetName().Version >= new System.Version(2, 2, 0, 0)) Case("keeps VPO spawning cache with the server spawner rewrite", () =>
        {
            Plugin.logger = new BepInEx.Logging.ManualLogSource("offline Serverbound");
            var vendor = new Harmony("dev.ontrigger.vpo");
            MethodInfo update = AccessTools.Method(typeof(SpawnSystem), "UpdateSpawning");
            MethodInfo list = AccessTools.Method(typeof(SpawnSystem), "UpdateSpawnList");
            Type spawnCache = vpo.GetType("ValheimPerformanceOptimizations.Patches.SpawnSystemSectorObjectsPatch", true)!;
            Type profiler = vpo.GetType("ValheimPerformanceOptimizations.Patches.MonoUpdatersProfilerPatch", true)!;
            vendor.PatchAll(spawnCache);
            vendor.Patch(update, transpiler: new HarmonyMethod(AccessTools.Method(profiler, "SpawnSystemUpdateSpawningTranspiler")));
            vendor.Patch(list, transpiler: new HarmonyMethod(AccessTools.Method(profiler, "SpawnSystemUpdateSpawnListTranspiler")));
            new Harmony(Core).PatchAll(typeof(Serverbound.Features.Core.SpawnSystem_UpdateSpawning_Patch));

            // Inspect the composed rewrites; this fixture does not execute a Unity scene.
            var updateCodes = PatchProcessor.GetCurrentInstructions(update);
            var listCodes = PatchProcessor.GetCurrentInstructions(list);
            MethodInfo serverSpawners = ((Func<RandEventSystem, SpawnSystem, List<SpawnSystem.SpawnData>>)Serverbound.Features.Core.GetCurrentSpawners).Method;
            Check(updateCodes.Any(c => c.Calls(serverSpawners)),
                "VPO displaced the server event-spawner rewrite");
            Check(!updateCodes.Any(c => c.Calls(AccessTools.Method(typeof(RandEventSystem), "GetCurrentSpawners"))),
                "local event-spawner call remains");
            Check(listCodes.Any(c => c.Calls(AccessTools.Method(spawnCache, "FindSectorObjectsCached")))
                && listCodes.Any(c => c.Calls(AccessTools.Method(spawnCache, "GetNrOfZDOInstancesCached"))),
                "VPO's sector or count cache was displaced");
        });
        Case("Core absent leaves all client-oriented vendor hooks intact", () =>
        {
            RegisterVendors(); string[] before = Snapshot(); Prepare(); Call(simulation, "Verify");
            Check(!Active && before.SequenceEqual(Snapshot()), "inactive Core changed hooks");
        });
        Case("removes only the eleven exact conflicting hooks and retains Core", () =>
        {
            RegisterCore(); RegisterVendors();
            MethodInfo target = AccessTools.Method(typeof(ZNetScene), "CreateDestroyObjects");
            new Harmony("Serverbound.Tests.Foreign").Patch(target, postfix: Hook(nameof(Noop)));
            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, string.Join("\n", errors));
            Check(messages.Count(m => m.Contains("removed 11 exact")) == 1, "removal count");
            Check(Snapshot().Any(s => s.Contains("Serverbound.Tests.Foreign")), "foreign patch removed");
            Check((bool)Call(simulation, "CoreActive")!, "Core removed");
            Check(!Harmony.GetAllPatchedMethods().SelectMany(m => Patches(m)).Any(p => IsConflict(p.PatchMethod)), "conflicting hooks remain");
            string[] after = Snapshot(); Call(simulation, "Verify"); Check(after.SequenceEqual(Snapshot()), "non-idempotent verification");
        });
        Type? missingPrefab = vcp.GetType("ValheimCommunityPatch.Patches.Correctness.MissingPrefabLogSpamPatch");
        if (missingPrefab != null) Case("retains VCP missing-prefab logging with nearest-player object ordering", () =>
        {
            var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/vcp-never-written.cfg"), false) { SaveOnConfigSet = false };
            Type config = vcp.GetType("ValheimCommunityPatch.ValConfig", true)!;
            FieldInfo configField = AccessTools.Field(config, "cfg");
            object? previousConfig = configField.GetValue(null);

            try
            {
                configField.SetValue(null, cfg);
                Call(missingPrefab, "BindConfig");
                RegisterCore(); RegisterVendors();
                MethodInfo target = AccessTools.Method(typeof(ZNetScene), "CreateObjectsSorted");
                Type ordering = typeof(Serverbound.Features.Core.ZNetScene_CreateObjectsSorted_Patch);
                MethodInfo nearest = AccessTools.Method(ordering, "NearestPeerDistanceSqr");
                MethodInfo sink = AccessTools.Method(missingPrefab, "DestroyedSink");
                new Harmony(Core).Patch(target, transpiler: new HarmonyMethod(AccessTools.Method(ordering, "Transpiler")));
                var vendor = new Harmony("MidnightsFX.ValheimCommunityPatch");
                vendor.PatchAll(missingPrefab);
                foreach ((string type, string method, string hook) in new[]
                {
                    ("SpawnQueueCachePatch", "CreateObjectsSorted", "CreateObjectsSortedPrefix"),
                    ("ZoneDiffRemovalPatch", "RemoveObjects", "RemoveObjectsPrefix")
                }) vendor.Patch(AccessTools.Method(typeof(ZNetScene), method), prefix: new HarmonyMethod(
                    AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance." + type, true), hook)));
                Serverbound.Settings.Configuration.compatVcpSpawnQueue = cfg.Bind("Compat", "ValheimCommunityPatchSpawnQueue", false);
                Serverbound.Settings.Configuration.compatVcpUnload = cfg.Bind("Compat", "ValheimCommunityPatchUnload", false);
                Plugin.logger = new BepInEx.Logging.ManualLogSource("offline Serverbound");
                Plugin.harmony = new Harmony(Plugin.PluginGUID);

                Prepare(); Call(simulation, "Verify"); ForkVcpHook().Invoke(null, null);

                var instructions = PatchProcessor.GetCurrentInstructions(target);
                Check(Active && instructions.Any(code => code.Calls(nearest)), "nearest-player ordering was lost");
                Check(instructions.Any(code => code.Calls(sink)), "VCP's missing-prefab logging was lost");
            }
            finally { configField.SetValue(null, previousConfig); }
        });
        Case("late registration activates the Serverbound's actual VCP takeover", () =>
        {
            RegisterCore(); RegisterVendors();
            var vendor = new Harmony("MidnightsFX.ValheimCommunityPatch");
            Type loading = vcp.GetType("ValheimCommunityPatch.Patches.Correctness.LoadingWaitPatch", true)!;
            Type prefetch = vcp.GetType("ValheimCommunityPatch.Patches.Performance.PortalPrefetchPatch", true)!;
            Type syncList = prefetch.GetNestedType("SyncListHooks", Flags)!;
            vendor.PatchAll(loading);
            vendor.PatchAll(prefetch); vendor.PatchAll(syncList);
            MethodInfo[] loadingTargets = { AccessTools.Method(typeof(ZNet), "OnNewConnection"), AccessTools.Method(typeof(ZDOMan), "Update"),
                AccessTools.Method(typeof(ZDOMan), "CreateSyncList") };
            Type[] loadingGroups = { loading, prefetch, syncList };
            MethodInfo[] loadingHooks = loadingTargets.SelectMany(Patches).Where(p => loadingGroups.Contains(p.PatchMethod.DeclaringType))
                .Select(p => p.PatchMethod).ToArray();
            Check(loadingHooks.Length == 4, "loading confirmation and portal prefetch hooks not registered");
            Type dirty = Assembly.LoadFrom(Path.Combine(upstream, "tune.dll")).GetType("ValheimTune.Patches.DirtyPatches", true)!;
            MethodInfo createSyncList = loadingTargets[2];
            new Harmony("akoozie.valheimtune").Patch(createSyncList,
                prefix: new HarmonyMethod(AccessTools.Method(dirty, "CreateSyncListPrefix")),
                postfix: new HarmonyMethod(AccessTools.Method(dirty, "CreateSyncListPostfix")));
            foreach ((string type, string target, string hook) in new[]
            {
                ("SpawnQueueCachePatch", "CreateObjectsSorted", "CreateObjectsSortedPrefix"),
                ("ZoneDiffRemovalPatch", "RemoveObjects", "RemoveObjectsPrefix")
            }) vendor.Patch(AccessTools.Method(typeof(ZNetScene), target), prefix: new HarmonyMethod(
                AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance." + type, true), hook)));
            var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/serverbound-never-written.cfg"), false) { SaveOnConfigSet = false };
            Type config = fork.GetType("Serverbound.Settings.Configuration", true)!;
            AccessTools.Field(config, "compatVcpSpawnQueue").SetValue(null, cfg.Bind("Compat", "ValheimCommunityPatchSpawnQueue", false));
            AccessTools.Field(config, "compatVcpUnload").SetValue(null, cfg.Bind("Compat", "ValheimCommunityPatchUnload", false));
            Type plugin = fork.GetType("Serverbound.Plugin", true)!;
            AccessTools.Field(plugin, "logger").SetValue(null, new BepInEx.Logging.ManualLogSource("offline Serverbound"));
            AccessTools.Field(plugin, "harmony").SetValue(null, new Harmony("org.serverbound.valheim"));
            // VCP registers other prefixes on this target. Removal must verify the exact
            // conflicting hook, rather than treating every hook under its owner as a conflict.
            MethodInfo unrelated = typeof(SimulationTests).GetMethod(nameof(Noop), Flags)!;
            vendor.Patch(AccessTools.Method(typeof(ZNetScene), "RemoveObjects"), prefix: new HarmonyMethod(unrelated));
            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, string.Join("\n", errors));
            Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(ZNetScene), "Awake"))!.Postfixes
                .Count(p => p.owner == ForkVcp && p.PatchMethod == ForkVcpHook()) == 1, "upstream hook not registered");
            ForkVcpHook().Invoke(null, null);
            foreach (string target in new[] { "CreateObjectsSorted", "RemoveObjects" })
                Check(!(Harmony.GetPatchInfo(AccessTools.Method(typeof(ZNetScene), target))?.Prefixes
                    .Any(p => p.owner == "MidnightsFX.ValheimCommunityPatch" && p.PatchMethod != unrelated) ?? false), "upstream takeover did not remove " + target);
            Check(Harmony.GetPatchInfo(AccessTools.Method(typeof(ZNetScene), "RemoveObjects"))!.Prefixes.Any(p => p.PatchMethod == unrelated), "unrelated same-owner prefix removed");
            Check(Active, "unrelated same-owner prefix incorrectly disabled simulation");
            Check((bool)Call(simulation, "CoreActive")!, "upstream takeover removed Core");
            Check(loadingTargets.SelectMany(Patches).Count(p => loadingHooks.Contains(p.PatchMethod)) == 4,
                "simulation takeover removed VCP loading confirmation or portal prefetch");
            Check(Patches(createSyncList).Count(p => p.owner == "akoozie.valheimtune") == 2, "Tune sync-list hooks removed");
            Check(PatchProcessor.GetSortedPatchMethods(createSyncList, Harmony.GetPatchInfo(createSyncList)!.Postfixes.ToArray())
                .Last().DeclaringType == syncList, "portal prefetch must append after Tune finishes its sync list");
        });
        Case("world takeover failure restores earlier object hooks and exact ordering", () =>
        {
            RegisterCore(); RegisterVendors();
            var vendor = new Harmony("MidnightsFX.ValheimCommunityPatch");
            MethodInfo target = AccessTools.Method(typeof(ZNetScene), "CreateObjectsSorted");
            MethodInfo hook = AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance.SpawnQueueCachePatch", true), "CreateObjectsSortedPrefix");
            vendor.Patch(target, prefix: new HarmonyMethod(hook) { priority = Priority.First, before = new[] { "audit.before" }, after = new[] { "audit.after" } });
            string[] before = Snapshot().Where(s => !s.Split(':')[1].StartsWith("org.serverbound.valheim")).ToArray();
            var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/serverbound-never-written.cfg"), false) { SaveOnConfigSet = false };
            Serverbound.Settings.Configuration.compatVcpSpawnQueue = cfg.Bind("Compat", "ValheimCommunityPatchSpawnQueue", false);
            Serverbound.Settings.Configuration.compatVcpUnload = cfg.Bind("Compat", "ValheimCommunityPatchUnload", false);
            Plugin.logger = new BepInEx.Logging.ManualLogSource("offline Serverbound");
            Plugin.harmony = new Harmony(Plugin.PluginGUID);
            Prepare(); Call(simulation, "Verify");
            Check(Active, "initial takeover failed");
            // The audited unload registration is deliberately absent at world startup.
            ForkVcpHook().Invoke(null, null);
            Check(!Active && before.SequenceEqual(Snapshot()), "partial takeover or Core remained after world failure");
            Patch restored = Patches(target).Single(p => p.PatchMethod == hook);
            Check(restored.priority == Priority.First && restored.before.SequenceEqual(new[] { "audit.before" }) && restored.after.SequenceEqual(new[] { "audit.after" }), "foreign ordering changed");
        });
        Type? hookAudit = vcp.GetType("ValheimCommunityPatch.HookAudit");
        Type? apiReceiver = vcp.GetType("ValheimCommunityPatch.APIReceiver");
        if (hookAudit != null && apiReceiver != null) Case("post-audit rollback warns that stood-down VCP fixes need a restart", () =>
        {
            Type registry = vcp.GetType("ValheimCommunityPatch.FixRegistry", true)!;
            Type vcpPlugin = vcp.GetType("ValheimCommunityPatch.ValheimCommunityPatch", true)!;
            FieldInfo vcpLog = AccessTools.Field(vcpPlugin, "Log");
            object? oldVcpLog = vcpLog.GetValue(null);
            var auditHooks = (System.Collections.IList)AccessTools.Field(hookAudit, "Hooks").GetValue(null)!;
            object auditReported = AccessTools.Field(hookAudit, "Reported").GetValue(null)!;
            object[] savedAuditHooks = auditHooks.Cast<object>().ToArray();
            object[] savedAuditReported = ((System.Collections.IEnumerable)auditReported).Cast<object>().ToArray();
            Type[] fixes =
            {
                vcp.GetType("ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch", true)!,
                vcp.GetType("ValheimCommunityPatch.Patches.Performance.SpawnQueueCachePatch", true)!,
                vcp.GetType("ValheimCommunityPatch.Patches.Performance.ZoneDiffRemovalPatch", true)!
            };
            MethodInfo getEntry = AccessTools.DeclaredMethod(registry, "Get");
            Type entryType = vcp.GetType("ValheimCommunityPatch.FixRegistry+Entry", true)!;
            FieldInfo outcomeField = AccessTools.Field(entryType, "Outcome");
            FieldInfo stoodDownField = AccessTools.Field(entryType, "StoodDown");
            FieldInfo switchField = AccessTools.Field(entryType, "Switch");
            FieldInfo offField = AccessTools.Field(switchField.FieldType, "_off");
            var savedEntries = fixes.Select(f =>
            {
                object e = getEntry.Invoke(null, new object[] { f })!;
                object sw = switchField.GetValue(e)!;
                return (Entry: e, Outcome: outcomeField.GetValue(e), StoodDown: stoodDownField.GetValue(e), Switch: sw, Off: offField.GetValue(sw));
            }).ToArray();

            try
            {
                vcpLog.SetValue(null, new BepInEx.Logging.ManualLogSource("offline VCP"));
                auditHooks.Clear();
                AccessTools.Method(auditReported.GetType(), "Clear").Invoke(auditReported, null);

                RegisterCore(); RegisterVendors();
                var vendor = new Harmony("MidnightsFX.ValheimCommunityPatch");
                foreach ((string type, string target, string hook) in new[]
                {
                    ("SpawnQueueCachePatch", "CreateObjectsSorted", "CreateObjectsSortedPrefix"),
                    ("ZoneDiffRemovalPatch", "RemoveObjects", "RemoveObjectsPrefix")
                }) vendor.Patch(AccessTools.Method(typeof(ZNetScene), target), prefix: new HarmonyMethod(
                    AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance." + type, true), hook)));
                string[] before = Snapshot().Where(s => !s.Split(':')[1].StartsWith("org.serverbound.valheim")).ToArray();
                foreach (Type fix in fixes)
                    AccessTools.DeclaredMethod(registry, "RecordPatched").Invoke(null, new object[] { fix, true });
                AccessTools.DeclaredMethod(hookAudit, "Snapshot").Invoke(null, new object[] { vendor });

                var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/serverbound-never-written.cfg"), false) { SaveOnConfigSet = false };
                Serverbound.Settings.Configuration.compatVcpSpawnQueue = cfg.Bind("Compat", "ValheimCommunityPatchSpawnQueue", false);
                Serverbound.Settings.Configuration.compatVcpUnload = cfg.Bind("Compat", "ValheimCommunityPatchUnload", false);
                Plugin.logger = new BepInEx.Logging.ManualLogSource("offline Serverbound");
                Plugin.harmony = new Harmony(Plugin.PluginGUID);

                Prepare(); Call(simulation, "Verify"); ForkVcpHook().Invoke(null, null);
                Check(Active && errors.Count == 0, string.Join("\n", errors));

                AccessTools.DeclaredMethod(hookAudit, "Report").Invoke(null, null);
                MethodInfo getFixState = AccessTools.DeclaredMethod(apiReceiver, "GetFixState");
                foreach (Type fix in fixes)
                    Check((int)getFixState.Invoke(null, new object[] { fix.Name })! == 3, fix.Name + " was not stood down by HookAudit");

                messages.Clear();
                errors.Clear();
                Plugin.DisableSimulation();
                Check(!Active, "simulation stayed active after DisableSimulation");
                Check(errors.Count == 1 && errors[0].StartsWith("Simulation: DISABLED"), "unexpected rollback error: " + string.Join(" | ", errors));
                Check(before.SequenceEqual(Snapshot()), "post-audit rollback did not restore vendor hooks");
                Check(messages.Any(m => m.Contains("restart") && fixes.All(f => m.Contains(f.Name))),
                    "rollback after VCP HookAudit did not warn that stood-down fixes need a restart: " + string.Join(" | ", messages));
            }
            finally
            {
                auditHooks.Clear();
                foreach (object item in savedAuditHooks) auditHooks.Add(item);
                MethodInfo clearReported = AccessTools.Method(auditReported.GetType(), "Clear");
                MethodInfo addReported = AccessTools.Method(auditReported.GetType(), "Add");
                clearReported.Invoke(auditReported, null);
                foreach (object item in savedAuditReported) addReported.Invoke(auditReported, new[] { item });
                foreach (var saved in savedEntries)
                {
                    outcomeField.SetValue(saved.Entry, saved.Outcome);
                    stoodDownField.SetValue(saved.Entry, saved.StoodDown);
                    offField.SetValue(saved.Switch, saved.Off);
                }
                vcpLog.SetValue(null, oldVcpLog);
            }
        });
        Case("failed rollback retains unrestored vendor hooks for retry", () =>
        {
            RegisterCore(); RegisterVendors();
            MethodInfo target = AccessTools.Method(typeof(ZNetScene), "CreateDestroyObjects");
            MethodInfo idlePrefix = AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch", true), "CreateDestroyObjectsPrefix");
            string[] before = Snapshot().Where(s => !s.Split(':')[1].StartsWith("org.serverbound.valheim")).ToArray();
            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, string.Join("\n", errors));

            var conflict = new Harmony("MidnightsFX.ValheimCommunityPatch");
            conflict.Patch(target, prefix: new HarmonyMethod(idlePrefix) { priority = Priority.Low });
            errors.Clear();
            Plugin.DisableSimulation();
            Check(errors.Any(e => e.Contains("rollback could not disable Serverbound")), "first rollback did not report changed-priority failure");

            conflict.Unpatch(target, idlePrefix);
            errors.Clear();
            Plugin.DisableSimulation();
            Check(errors.Count == 1 && errors[0].StartsWith("Simulation: DISABLED"), "retry rollback failed: " + string.Join(" | ", errors));
            Check(before.SequenceEqual(Snapshot()), "retry rollback did not restore the retained vendor hook");
        });
        Case("duplicate Prepare restores an active takeover before verifying again", () =>
        {
            RegisterCore(); RegisterVendors();
            string[] before = Snapshot().Where(s => !s.Split(':')[1].StartsWith("org.serverbound.valheim")).ToArray();
            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, string.Join("\n", errors));

            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, "duplicate Prepare/Verify lost the active takeover: " + string.Join("\n", errors));
            Plugin.DisableSimulation();
            Check(before.SequenceEqual(Snapshot()), "rollback after duplicate Prepare/Verify lost vendor hooks");
        });
        Case("already registered Serverbound VCP takeover is retained without duplication", () =>
        {
            RegisterCore(); RegisterVendors();
            MethodInfo target = AccessTools.Method(typeof(ZNetScene), "Awake");
            new Harmony(ForkVcp).Patch(target, postfix: new HarmonyMethod(ForkVcpHook()));
            Prepare(); Call(simulation, "Verify");
            Check(Active && errors.Count == 0, string.Join("\n", errors));
            Check(Harmony.GetPatchInfo(target)!.Postfixes.Count(p => p.PatchMethod == ForkVcpHook()) == 1, "duplicated upstream hook");
            Check(!messages.Any(m => m.Contains("registered the Serverbound's existing")), "existing hook was reinstalled");
        });
        Case("missing takeover after world initialization rejects and disables Serverbound", () =>
        {
            RegisterCore(); RegisterVendors();
            AccessTools.Field(ForkVcpHook().DeclaringType, "s_done").SetValue(null, true);
            string[] before = Snapshot(); Prepare(); Call(simulation, "Verify");
            Check(!Active && VanillaFallback(before), "already-run takeover was silently registered again");
        });
        Case("missing vendor hook rejects the whole removal transaction and disables Serverbound", () =>
        {
            RegisterCore(); RegisterVendors();
            MethodInfo hook = AccessTools.Method(vcp.GetType("ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch", true), "CreateDestroyObjectsPostfix");
            new Harmony("MidnightsFX.ValheimCommunityPatch").Unpatch(AccessTools.Method(typeof(ZNetScene), "CreateDestroyObjects"), hook);
            string[] before = Snapshot(); Prepare(); Call(simulation, "Verify");
            Check(!Active && VanillaFallback(before), "partial removal on rejection");
        });
        foreach (string changedGuid in new[] { "dev.ontrigger.vpo", "MidnightsFX.ValheimCommunityPatch" })
        {
            Case("changed " + changedGuid + " build is rejected and disables Serverbound", () =>
            {
                RegisterCore(); RegisterVendors(); string[] before = Snapshot();
                Func<string, Assembly?> resolve = guid => guid == changedGuid ? typeof(SimulationTests).Assembly
                    : guid == "org.serverbound.valheim" ? fork : guid == "dev.ontrigger.vpo" ? vpo
                    : guid == "MidnightsFX.ValheimCommunityPatch" ? vcp : null;
                Call(simulation, "Prepare", resolve); Call(simulation, "Verify");
                Check(!Active && VanillaFallback(before), "changed vendor mutated state");
            });
        }
        Case("removal failure restores the vendor hooks and disables Serverbound", () =>
        {
            RegisterCore(); RegisterVendors(); string[] before = Snapshot(); Prepare(); removals = 0;
            var failure = new Harmony("Serverbound.Tests.Failure");
            failure.Patch(AccessTools.Method(typeof(Harmony), "Unpatch", new[] { typeof(MethodBase), typeof(MethodInfo) }), prefix: Hook(nameof(FailRemoval)));
            try { Call(simulation, "Verify"); }
            finally { failure.UnpatchSelf(); }
            Check(!Active && VanillaFallback(before), "vendor hooks not restored or Serverbound retained");
        });
        Case("headless owner skill hooks resolve against actual installed implementations", () =>
        {
            RegisterCore(); RegisterVendors(); Prepare(); Call(simulation, "Verify");
            BindSkillConfig(); RegisterTreeVendor(); Call(skills, "Prepare", impact); Call(skills, "Verify");
            Check(errors.Count == 0, string.Join("\n", errors));
            Check(messages.Any(m => m.StartsWith("OwnerSkills: APPLIED")), "skill module inactive");
            MethodInfo tree = AccessTools.Method(typeof(TreeBase), "RPC_Damage");
            Check(Harmony.GetPatchInfo(tree)!.Transpilers.Any(p => p.owner == "org.serverbound.valheim.OwnerSkills"), "tree anchor patch missing");
            Check(!Harmony.GetPatchInfo(tree)!.Transpilers.Any(p => p.PatchMethod.DeclaringType!.Assembly == impact), "old tree transpiler retained");
            foreach (Type type in new[] { typeof(MineRock), typeof(MineRock5), typeof(TreeBase), typeof(TreeLog), typeof(Destructible) })
                Check(Harmony.GetPatchInfo(AccessTools.Method(type, type == typeof(MineRock) ? "RPC_Hit" : "RPC_Damage"))!
                    .Prefixes.Any(p => p.owner == "org.serverbound.valheim.OwnerSkills"), "missing resource context " + type);
        });
        Case("tree bonus moves to the felling branch and rejects unknown shapes", () =>
        {
            var original = PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(TreeBase), "RPC_Damage")).ToArray();
            var result = ((IEnumerable<CodeInstruction>)Call(skills, "FixTreeAnchor", (object)original)!).ToArray();
            int added = Array.FindIndex(result, c => c.operand is MethodInfo m && m.Name == "TreeDrops");
            Check(added > 0 && result[added - 2].opcode == OpCodes.Bgt_Un, "wrong health branch");
            Check(result.Length == original.Length + 2, "unexpected rewrite");
            Reject(() => Call(skills, "FixTreeAnchor", (object)new[] { new CodeInstruction(OpCodes.Nop) }));
        });
        Case("rewrites the real local-player and skill calls without changing formulas", () =>
        {
            foreach ((string type, string method) in new[]
            {
                ("ImpactfulSkills.patches.Mining", "IncreaseMiningDrops"),
                ("ImpactfulSkills.patches.Woodcutting", "IncreaseWoodDrops"),
                ("ImpactfulSkills.patches.AnimalWhisper+IncreaseTamingSpeed", "Prefix"),
                ("ImpactfulSkills.patches.AnimalWhisper+ScaleTamedAnimalLoot", "Postfix")
            })
            {
                var original = PatchProcessor.GetOriginalInstructions(AccessTools.Method(impact.GetType(type, true), method)).ToArray();
                var result = ((IEnumerable<CodeInstruction>)Call(skills, "RewriteContext", (object)original)!).ToArray();
                // ImpactfulSkills 0.25.0 handles taming through its own published level and RPC, with no local-player read to replace.
                bool vendorOwned = method == "Prefix" && type.EndsWith("IncreaseTamingSpeed") && impact.GetName().Version >= new System.Version(0, 25, 0, 0);
                Check(result.Length == original.Length && (vendorOwned || result.Any(c => c.operand is MethodInfo m && m.Name == "Actor")), "context replacement");
                Check(original.Where(c => c.opcode == OpCodes.Ldc_R4).Select(c => c.operand)
                    .SequenceEqual(result.Where(c => c.opcode == OpCodes.Ldc_R4).Select(c => c.operand)), "formula constants changed");
                Check(!result.Any(c => c.opcode == OpCodes.Ldsfld && c.operand is FieldInfo f && f.Name == "m_localPlayer"), "local player retained");
            }
        });
        ServerSkillTests.Run(impact, skills, test, () =>
        {
            Cleanup(); errors.Clear(); messages.Clear();
            RegisterCore(); RegisterVendors(); Prepare(); Call(simulation, "Verify");
            BindSkillConfig(); RegisterTreeVendor(); Call(skills, "Prepare", impact); Call(skills, "Verify");
            Check(errors.Count == 0, string.Join("\n", errors));
        });
        Cleanup();
    }

    private static void RegisterCore(Assembly? source = null)
    {
        foreach ((Type type, string method, string patch) in new[]
        {
            (typeof(ZNetScene), "CreateDestroyObjects", "CreateDestroyObjects_Patch"),
            (typeof(ZDOMan), "ReleaseNearbyZDOS", "ZDOMan_ReleaseNearbyZDOS_Patch"),
            (typeof(ZoneSystem), "Update", "ZoneSystem_Update_Patch")
        }) new Harmony(Core).Patch(AccessTools.Method(type, method), prefix: new HarmonyMethod(AccessTools.Method(
            (source ?? fork).GetType("Serverbound.Features.Core+" + patch, true), "Prefix")));
    }
    // A rejected integration leaves every vendor hook in place and no Serverbound hook except its console capture.
    private static bool VanillaFallback(string[] before) => errors.Count == 2 && errors[1].StartsWith("Simulation: DISABLED")
        && before.Where(s => !s.Split(':')[1].StartsWith("org.serverbound.valheim")).SequenceEqual(Snapshot());
    private static void RegisterVendors()
    {
        new Harmony("dev.ontrigger.vpo").PatchAll(vpo.GetType("ValheimPerformanceOptimizations.Patches.ObjectManagement.ZNetSceneObjectManagementPatch", true)!);
        new Harmony("dev.ontrigger.vpo").PatchAll(vpo.GetType("ValheimPerformanceOptimizations.Patches.ObjectManagement.ZDOManReleaseNearbyPatch", true)!);
        Type idle = vcp.GetType("ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch", true)!;
        new Harmony("MidnightsFX.ValheimCommunityPatch").Patch(AccessTools.Method(typeof(ZNetScene), "CreateDestroyObjects"),
            prefix: new HarmonyMethod(AccessTools.Method(idle, "CreateDestroyObjectsPrefix")),
            postfix: new HarmonyMethod(AccessTools.Method(idle, "CreateDestroyObjectsPostfix")));
    }
    private static void RegisterTreeVendor() => new Harmony("MidnightsFX.ImpactfulSkills").PatchAll(
        impact.GetType("ImpactfulSkills.patches.Woodcutting+DamageHandler_Apply_Patch", true)!);
    private static void BindSkillConfig()
    {
        var cfg = new ConfigFile(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sandbox/skills-never-written.cfg"), false) { SaveOnConfigSet = false };
        Type config = impact.GetType("ImpactfulSkills.ValConfig", true)!;
        foreach (string key in new[] { "EnableAnimalWhisper", "EnableMining", "EnableWoodcutting" })
            AccessTools.Field(config, key).SetValue(null, cfg.Bind("test", key, true));
        AccessTools.Field(config, "AnimalHandlingLootRange").SetValue(null, cfg.Bind("test", "AnimalHandlingLootRange", 20f));
    }
    private static bool Active => (bool)simulation.GetProperty("Active", Flags)!.GetValue(null);
    private static MethodInfo ForkVcpHook() => AccessTools.Method(fork.GetType(
        "Serverbound.Compatibility.VcpObjectPassPatch+ZNetScene_Awake_Patch", true), "Postfix");
    private static void Prepare()
    {
        Func<string, Assembly?> resolve = guid => guid == "org.serverbound.valheim" ? fork
            : guid == "dev.ontrigger.vpo" ? vpo : guid == "MidnightsFX.ValheimCommunityPatch" ? vcp : null;
        Call(simulation, "Prepare", resolve);
    }
    private static object? Call(Type type, string name, params object[] args) => type.GetMethod(name, Flags)!.Invoke(null, args);
    private static HarmonyMethod Hook(string name) => new HarmonyMethod(typeof(SimulationTests).GetMethod(name, Flags)!);
    private static void Noop() { }
    private static void FailRemoval(MethodInfo patch)
    {
        if (patch.DeclaringType!.Assembly == vpo && ++removals == 2) throw new InvalidOperationException("test removal failure");
    }
    private static IEnumerable<Patch> Patches(MethodBase method)
    {
        var p = Harmony.GetPatchInfo(method)!;
        return p.Prefixes.Concat(p.Postfixes).Concat(p.Transpilers).Concat(p.Finalizers).Concat(p.ILManipulators);
    }
    private static string[] Snapshot() => Harmony.GetAllPatchedMethods().SelectMany(m => Patches(m).Select(p =>
        m.DeclaringType!.FullName + "." + m.Name + ":" + p.owner + ":" + p.PatchMethod.DeclaringType!.FullName + "." + p.PatchMethod.Name))
        .OrderBy(s => s).ToArray();
    private static bool IsConflict(MethodInfo method) => method.DeclaringType!.FullName!.Contains("ZNetSceneObjectManagementPatch")
        || method.DeclaringType.FullName.Contains("ZDOManReleaseNearbyPatch") || method.DeclaringType.FullName.Contains("SceneIdleSkipPatch");
    private static void Cleanup()
    {
        SimulationPatch.Deactivate();
        try { SimulationPatch.RestoreVendors(); } catch { }
        foreach (string owner in Harmony.GetAllPatchedMethods().SelectMany(m => Harmony.GetPatchInfo(m)!.Owners).Distinct().ToArray())
            if ((owner.StartsWith("Serverbound.") || owner.StartsWith("org.serverbound.valheim")) || owner == Core || owner == ForkVcp || owner == "dev.ontrigger.vpo" || owner == "MidnightsFX.ValheimCommunityPatch"
                || owner == "MidnightsFX.ImpactfulSkills" || owner == "akoozie.valheimtune") new Harmony(owner).UnpatchSelf();
        AccessTools.Field(ForkVcpHook().DeclaringType, "s_done").SetValue(null, false);
    }
    private static void Reject(Action action)
    {
        try { action(); } catch (InvalidOperationException) { return; } catch (NotSupportedException) { return; }
        catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException || e.InnerException is NotSupportedException) { return; }
        throw new Exception("expected rejection");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
