using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Serverbound.Compatibility
{
    // Removal is delayed until Start: StartupAccelerator defers vendor registrations.
    internal static class SimulationPatch
    {
        internal const string ServerboundGuid = Plugin.PluginGUID;
        internal const string CoreOwner = ServerboundGuid + ".Core";
        private const string CompatOwner = ServerboundGuid + "." + nameof(VcpObjectPassPatch);
        private const string VpoGuid = "dev.ontrigger.vpo";
        private const string VcpGuid = "MidnightsFX.ValheimCommunityPatch";
        private const int VcpStateStoodDown = 3;
        private static readonly string[] VpoHashes =
        {
            "614CD643343E2E2D182BA4B50AA8C96D8FEDB8E09A16C6AA0018BAD222D6EE70",
            "5BC06CD13EECAFDE08384DD1DB6B3B56073B93E9EF2F6CB3835782B305E19AC7",
            "E7F44265DA04E5809530F1212980DB23BB00645CA51BD2B45907CBDAD82B4F1F",
            "749149620CC43ADF048B609DE057D6F8155DF65CE98620C670E0DB02417844E8",
            "B44AA55759C0464ED10B0F1AC1E8FC8C5916A537E1FA1BD47A8B473ADFCFBE29",
            "5C5ABE8A4434C22F48A536896F856299AFE8285466685F2C0D434118D0055721"
        };
        private static Assembly? vpo, vcp;
        private static readonly List<(MethodBase Target, Patch Hook, HarmonyPatchType Kind)> takenOver = new List<(MethodBase, Patch, HarmonyPatchType)>();
        private static bool pending;
        internal static Assembly? VcpAssembly => vcp;
        internal static bool Active { get; private set; }

        internal static void Prepare(Func<string, Assembly?> resolve)
        {
            if (Active || takenOver.Count != 0) RestoreVendors();
            else
            {
                VcpBaseSpawnsPatch.Reset();
                VcpSpawningPatch.Reset();
            }
            Active = false;
            vpo = resolve(VpoGuid); vcp = resolve(VcpGuid);
            pending = true;
        }

        internal static void Deactivate() { Active = false; pending = false; }

        internal static bool CoreActive()
        {
            if (CoreVerification.Failed) return false;

            foreach ((Type type, string target, string patch) in new[]
            {
                (typeof(ZNetScene), "CreateDestroyObjects", "CreateDestroyObjects_Patch"),
                (typeof(ZDOMan), "ReleaseNearbyZDOS", "ZDOMan_ReleaseNearbyZDOS_Patch"),
                (typeof(ZoneSystem), "Update", "ZoneSystem_Update_Patch")
            })
            {
                Type hookType = typeof(Features.Core).GetNestedType(patch)!;
                MethodInfo hook = AccessTools.DeclaredMethod(hookType, "Prefix");
                Patches? info = Harmony.GetPatchInfo(AccessTools.DeclaredMethod(type, target));
                if (info == null || !info.Prefixes.Any(p => p.owner == CoreOwner && p.PatchMethod == hook)) return false;
            }
            return true;
        }

        internal static void Verify()
        {
            if (!pending) return;
            pending = false;
            var removed = new List<(MethodBase Target, Patch Hook, HarmonyPatchType Kind)>();
            (MethodInfo Target, MethodInfo Hook)? addedCompat = null;
            bool core = false;
            try
            {
                if (!CoreActive())
                {
                    CompatibilityInstaller.Info("Simulation: Core not active on this process; object-management patches retained.");
                    return;
                }
                core = true;
                
                Guard.GameBuild(ExpectedBuilds.Server);
                var hooks = new List<(MethodBase Target, Patch Hook, HarmonyPatchType Kind)>();
                (MethodInfo Target, MethodInfo Hook)? missingCompat = null;
                if (vpo != null)
                {
                    Guard.Build(vpo, VpoHashes);
                    Type group = Guard.Type(vpo, "ValheimPerformanceOptimizations.Patches.ObjectManagement.ZNetSceneObjectManagementPatch");
                    Type release = Guard.Type(vpo, "ValheimPerformanceOptimizations.Patches.ObjectManagement.ZDOManReleaseNearbyPatch");
                    foreach ((Type targetType, string target, string method, HarmonyPatchType kind) in new[]
                    {
                        (typeof(ZNetScene), "CreateDestroyObjects", "ZNetScene_CreateDestroyObjects_Prefix", HarmonyPatchType.Prefix),
                        (typeof(ZDOMan), "AddToSector", "ZDOMan_AddToSector_Postfix", HarmonyPatchType.Postfix),
                        (typeof(ZDO), "InvalidateSector", "ZDO_InvalidateSector_Postfix", HarmonyPatchType.Postfix),
                        (typeof(ZDOMan), "HandleDestroyedZDO", "ZDOMan_HandleDestroyedZDO_Postfix", HarmonyPatchType.Postfix),
                        (typeof(ZDO), "Deserialize", "ZDO_Deserialize_Postfix", HarmonyPatchType.Postfix),
                        (typeof(ZNetScene), "AddInstance", "ZNetScene_AddInstance_Postfix", HarmonyPatchType.Postfix),
                        (typeof(ZNetScene), "Destroy", "ZNetScene_Destroy_Prefix", HarmonyPatchType.Prefix),
                        (typeof(ZNetScene), "Shutdown", "ZNetScene_Shutdown_Prefix", HarmonyPatchType.Prefix)
                    }) hooks.Add(ExactHook(targetType, target, AccessTools.DeclaredMethod(group, method), VpoGuid, kind));
                    hooks.Add(ExactHook(typeof(ZDOMan), "ReleaseNearbyZDOS", AccessTools.DeclaredMethod(release, "Prefix"), VpoGuid, HarmonyPatchType.Prefix));
                }
                if (vcp != null)
                {
                    Guard.Build(vcp, ExpectedBuilds.ValheimCommunityPatch);
                    Type group = Guard.Type(vcp, "ValheimCommunityPatch.Patches.Performance.SceneIdleSkipPatch");
                    hooks.Add(ExactHook(typeof(ZNetScene), "CreateDestroyObjects", AccessTools.DeclaredMethod(group, "CreateDestroyObjectsPrefix"), VcpGuid, HarmonyPatchType.Prefix));
                    hooks.Add(ExactHook(typeof(ZNetScene), "CreateDestroyObjects", AccessTools.DeclaredMethod(group, "CreateDestroyObjectsPostfix"), VcpGuid, HarmonyPatchType.Postfix));
                    Type compat = typeof(VcpObjectPassPatch.ZNetScene_Awake_Patch);
                    MethodInfo target = Guard.Method(typeof(ZNetScene), "Awake", typeof(void));
                    MethodInfo hook = Guard.Method(compat, "Postfix", typeof(void));
                    if (!All(target).Any(p => p.PatchMethod == hook))
                    {
                        if (VcpObjectPassPatch.ZNetScene_Awake_Patch.s_done)
                            throw new NotSupportedException("Serverbound VCP takeover already ran but its registration is missing.");
                        missingCompat = (target, hook);
                    }
                    else ExactHook(typeof(ZNetScene), "Awake", hook, CompatOwner, HarmonyPatchType.Postfix);
                }
                foreach (var hook in hooks)
                {
                    removed.Add(hook);
                    new Harmony(Plugin.PluginGUID + ".Simulation").Unpatch(hook.Target, hook.Hook.PatchMethod);
                    if (All(hook.Target).Any(p => p.PatchMethod == hook.Hook.PatchMethod))
                        throw new InvalidOperationException("Conflicting vendor hook remains after removal: " + Guard.Name(hook.Hook.PatchMethod));
                }
                if (missingCompat.HasValue)
                {
                    // Recover a missing lifecycle registration before world initialization.
                    addedCompat = missingCompat;
                    new Harmony(CompatOwner).Patch(addedCompat.Value.Target, postfix: new HarmonyMethod(addedCompat.Value.Hook));
                    ExactHook(typeof(ZNetScene), "Awake", addedCompat.Value.Hook, CompatOwner, HarmonyPatchType.Postfix);
                    CompatibilityInstaller.Info("Simulation: registered Serverbound's VCP takeover after chainloading.");
                }
                if (!CoreActive()) throw new InvalidOperationException("Core changed during integration.");
                if (vcp != null)
                {
                    VcpSpawningPatch.Install(vcp);
                    VcpBaseSpawnsPatch.Install(vcp);
                }
                takenOver.AddRange(removed);
                Active = true;
                CompatibilityInstaller.Info($"Simulation: APPLIED; removed {removed.Count} exact server-side VPO/VCP hooks; Core retained.");
            }
            catch (Exception error)
            {
                if (addedCompat.HasValue)
                {
                    try { new Harmony(CompatOwner).Unpatch(addedCompat.Value.Target, addedCompat.Value.Hook); }
                    catch (Exception rollback) { CompatibilityInstaller.Error("Simulation: Serverbound VCP registration rollback failed. " + rollback); }
                }
                foreach (var hook in removed)
                {
                    try { Restore(hook); }
                    catch (Exception rollback) { CompatibilityInstaller.Error("Simulation: rollback failed; inspect Harmony state before launch. " + rollback); }
                }
                CompatibilityInstaller.Error("Simulation: REJECTED BUILD/REGISTRATIONS; required launch gate failed. " + error);
                // Restored vendor object management cannot coexist with Core.
                if (core) Plugin.DisableSimulation();
            }
        }

        internal static void RememberRemoved((MethodBase Target, Patch Hook, HarmonyPatchType Kind) hook) => takenOver.Add(hook);

        internal static void RestoreVendors()
        {
            var failures = new List<Exception>();
            try { VcpBaseSpawnsPatch.Reset(); }
            catch (Exception failure) { failures.Add(failure); }
            try { VcpSpawningPatch.Reset(); }
            catch (Exception failure) { failures.Add(failure); }
            var restoredVcpFixes = new SortedSet<string>(StringComparer.Ordinal);
            var remaining = new List<(MethodBase Target, Patch Hook, HarmonyPatchType Kind)>();
            foreach (var hook in takenOver)
            {
                try
                {
                    Restore(hook);
                    if (hook.Hook.owner == VcpGuid && hook.Hook.PatchMethod.DeclaringType != null)
                    {
                        Type fixType = hook.Hook.PatchMethod.DeclaringType;
                        while (fixType.DeclaringType != null) fixType = fixType.DeclaringType;
                        restoredVcpFixes.Add(fixType.Name);
                    }
                }
                catch (Exception failure)
                {
                    remaining.Add(hook);
                    failures.Add(failure);
                }
            }
            takenOver.Clear();
            takenOver.AddRange(remaining);
            WarnIfVcpStoodDown(restoredVcpFixes);
            if (failures.Count != 0) throw new AggregateException("Vendor hook restoration failed; stop the server.", failures);
        }

        private static void WarnIfVcpStoodDown(SortedSet<string> fixIds)
        {
            if (vcp == null || fixIds.Count == 0) return;
            MethodInfo? getFixState = vcp.GetType("ValheimCommunityPatch.APIReceiver")?
                .GetMethod("GetFixState", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
            if (getFixState == null || getFixState.ReturnType != typeof(int)) return;
            var stoodDown = new List<string>();
            foreach (string fixId in fixIds)
            {
                try
                {
                    if ((int)getFixState.Invoke(null, new object[] { fixId })! == VcpStateStoodDown)
                        stoodDown.Add(fixId);
                }
                catch (Exception error)
                {
                    CompatibilityInstaller.Warning($"Simulation: could not check ValheimCommunityPatch state for {fixId}: {error.Message}");
                }
            }
            if (stoodDown.Count != 0)
            {
                CompatibilityInstaller.Warning($"Simulation: ValheimCommunityPatch already stood down {string.Join(", ", stoodDown)} for this session; restoring their hooks does not re-enable them until the server restarts.");
            }
        }

        internal static IEnumerable<Patch> All(MethodBase target)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            return info == null ? Enumerable.Empty<Patch>() : info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers)
                .Concat(info.Finalizers).Concat(info.ILManipulators);
        }

        internal static (MethodBase Target, Patch Hook, HarmonyPatchType Kind) ExactHook(Type type, string name,
            MethodInfo method, string owner, HarmonyPatchType kind)
        {
            MethodInfo target = AccessTools.DeclaredMethod(type, name);
            return ExactHook(target, method, owner, kind);
        }

        internal static (MethodBase Target, Patch Hook, HarmonyPatchType Kind) ExactHook(MethodBase target,
            MethodInfo method, string owner, HarmonyPatchType kind)
        {
            Patches? info = Harmony.GetPatchInfo(target);
            Patch[] all = All(target).Where(p => p.PatchMethod == method).ToArray();
            IEnumerable<Patch> expected = info == null ? Enumerable.Empty<Patch>()
                : kind == HarmonyPatchType.Prefix ? info.Prefixes : kind == HarmonyPatchType.Postfix ? info.Postfixes : info.Transpilers;
            if (all.Length != 1 || all[0].owner != owner || !expected.Contains(all[0]))
                throw new NotSupportedException($"Expected one {owner} {kind}: {Guard.Name(method)} on {Guard.Name(target)}.");
            return (target, all[0], kind);
        }

        internal static void Restore((MethodBase Target, Patch Hook, HarmonyPatchType Kind) hook)
        {
            if (All(hook.Target).Any(p => p.PatchMethod == hook.Hook.PatchMethod))
            {
                Patch actual = ExactHook(hook.Target, hook.Hook.PatchMethod, hook.Hook.owner, hook.Kind).Hook;
                if (actual.priority != hook.Hook.priority || !actual.before.SequenceEqual(hook.Hook.before)
                    || !actual.after.SequenceEqual(hook.Hook.after) || actual.debug != hook.Hook.debug)
                    throw new InvalidOperationException("Existing vendor hook has changed ordering: " + Guard.Name(hook.Hook.PatchMethod));
                return;
            }
            var method = new HarmonyMethod(hook.Hook.PatchMethod, hook.Hook.priority, hook.Hook.before, hook.Hook.after, hook.Hook.debug);
            var owner = new Harmony(hook.Hook.owner);
            if (hook.Kind == HarmonyPatchType.Prefix) owner.Patch(hook.Target, prefix: method);
            else if (hook.Kind == HarmonyPatchType.Postfix) owner.Patch(hook.Target, postfix: method);
            else owner.Patch(hook.Target, transpiler: method);
            ExactHook(hook.Target, hook.Hook.PatchMethod, hook.Hook.owner, hook.Kind);
        }
    }
}
