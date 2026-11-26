using System;
using System.Reflection;
using HarmonyLib;

namespace UnityExplorer
{
    /// <summary>
    /// UnityExplorer is compiled against HarmonyX, which marks the classic five-argument
    /// <c>Harmony.Patch(MethodBase, HarmonyMethod, HarmonyMethod, HarmonyMethod, HarmonyMethod)</c>
    /// overload as an obsolete error in favour of a six-argument one that also takes an IL
    /// manipulator. Games that ship upstream Harmony 2.x only have the five-argument overload, so a
    /// direct call to the six-argument one throws <see cref="MissingMethodException"/> at runtime.
    /// Resolving the five-argument overload reflectively works with both libraries.
    /// </summary>
    internal static class HarmonyCompat
    {
        private static readonly MethodInfo Patch5 = typeof(Harmony).GetMethod(
            "Patch",
            BindingFlags.Public | BindingFlags.Instance,
            null,
            new[]
            {
                typeof(MethodBase),
                typeof(HarmonyMethod),
                typeof(HarmonyMethod),
                typeof(HarmonyMethod),
                typeof(HarmonyMethod),
            },
            null);

        internal static void Patch(
            Harmony harmony,
            MethodBase target,
            HarmonyMethod prefix = null,
            HarmonyMethod postfix = null,
            HarmonyMethod transpiler = null,
            HarmonyMethod finalizer = null)
        {
            if (Patch5 == null)
            {
                throw new MissingMethodException("Harmony.Patch(MethodBase, HarmonyMethod, HarmonyMethod, HarmonyMethod, HarmonyMethod)");
            }

            try
            {
                Patch5.Invoke(harmony, new object[] { target, prefix, postfix, transpiler, finalizer });
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }
    }
}
