using System.Reflection;
using MonoMod.Core.Platforms;
using Terraria;

namespace MobileLauncher.Patches.Compatibility;

internal static class ParticleUpdateCompatibility
{
    // Keep the existing call site hookable. Daybreak edits DoUpdateInWorld before Returnal
    // hooks this tiny method. Once inlined, the compiled caller only updates vanilla particles.
    // No extra tick, retained mod delegates or changes to pause / frame-splitting semantics.
    internal static bool Prepare()
    {
        try
        {
            var update = typeof(Main).GetMethod(nameof(Main.UpdateParticleSystems),
                BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (update?.ReturnType != typeof(void)) return false;

            // The two bundled MonoMod versions differ by an optional RuntimeMethodHandle.
            var platform = PlatformTriple.Current;
            const string name = nameof(PlatformTriple.TryDisableInlining);
            var method = typeof(PlatformTriple).GetMethod(name, [typeof(MethodBase)]);
            var result = method != null
                ? method.Invoke(platform, [update])
                : typeof(PlatformTriple).GetMethod(name, [typeof(MethodBase), typeof(RuntimeMethodHandle)])
                    ?.Invoke(platform, [update, update.MethodHandle]);
            if (result is true) return true;
            Console.WriteLine("[MobilePatches] Particle update inlining control unavailable.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePatches] Could not protect particle updates: {ex.GetBaseException().Message}");
        }
        return false;
    }
}
