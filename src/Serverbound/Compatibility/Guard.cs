using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using HarmonyLib;
namespace Serverbound.Compatibility
{
    public static class Guard
    {
        /*
            The game's own assembly changes with every Valheim update, even one that touches none of
            the code this mod patches. Refusing every unlisted build kept the mod off until a new
            release listed the hash. Unless StrictGameBuild is set, an unlisted game build is logged
            once and accepted: CoreVerification still disables simulation if a required rewrite does
            not apply, and VanillaDrift still reports replaced methods that changed. Mod builds
            (ImpactfulSkills, VCP, VPO, OdinShip ...) keep their exact checks through Build.
        */
        public static bool StrictGameBuild;
        private static readonly HashSet<string> reportedGameBuilds = new HashSet<string>();

        public static void Build(Assembly assembly, params string[] expectedHashes)
        {
            string actual = Hash(assembly);
            if (!expectedHashes.Contains(actual))
                throw new NotSupportedException($"{assembly.GetName().Name} build changed; expected "
                    + $"{string.Join(" or ", expectedHashes)}, found {actual}. Re-audit required.");
        }

        public static void GameBuild(params string[] expectedHashes) => GameBuild(typeof(ZNet).Assembly, expectedHashes);

        // True when the build is one of the listed, audited builds.
        public static bool GameBuild(Assembly assembly, params string[] expectedHashes)
        {
            if (StrictGameBuild)
            {
                Build(assembly, expectedHashes);
                return true;
            }
            string actual = Hash(assembly);
            if (expectedHashes.Contains(actual)) return true;
            bool first;
            lock (reportedGameBuilds) first = reportedGameBuilds.Add(actual);
            if (first)
                CompatibilityInstaller.Warning($"{assembly.GetName().Name} build {actual} is not one Serverbound was audited on; "
                    + "continuing because [Compatibility] StrictGameBuild is off. Check the log for Core and Vanilla drift warnings.");
            return false;
        }

        internal static bool Matches(Assembly assembly, params string[] expectedHashes) => expectedHashes.Contains(Hash(assembly));

        private static string Hash(Assembly assembly)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream file = File.OpenRead(assembly.Location))
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
        }

        internal static Type Type(Assembly assembly, string name) =>
            assembly.GetType(name, throwOnError: true)!;

        internal static MethodInfo Method(Type type, string name, Type returnType, params Type[] parameters)
        {
            MethodInfo? method = type.GetMethod(name,
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null, parameters, null);

            if (method == null || method.ReturnType != returnType)
            {
                throw new MissingMethodException(type.FullName, name);
            }

            return method;
        }

        internal static HarmonyMethod Hook(Type type, string name, int priority = Priority.Normal)
        {
            return new HarmonyMethod(AccessTools.DeclaredMethod(type, name)) { priority = priority };
        }

        internal static void Registered(MethodBase target)
        {
            CompatibilityInstaller.Info($"Registered: {Name(target)}");
        }

        internal static string Name(MethodBase target)
        {
            return $"{target.DeclaringType!.Assembly.GetName().Name}:{target.DeclaringType.FullName}.{target.Name}";
        }
    }
}
