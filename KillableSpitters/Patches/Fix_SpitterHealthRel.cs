using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using KillableSpitters.Patches.Spitters;

namespace KillableSpitters.Patches;

/// <summary>
/// Makes InfectionSpitterDamage.GetHealthRel() return the spitter's real health
/// instead of vanilla's hardcoded 0. Mods like ExtraWeaponCustomization use
/// "GetHealthRel() > 0" as a liveness check, so without this they treat every
/// spitter as dead and won't damage it (EWC projectiles and DoTs).
///
/// This is not a Harmony patch on purpose. `GetHealthRel() => 0f` is a trivial
/// body, and IL2CPP folds identical bodies into one native function (ICF), so
/// detouring it would hit every other folded "return 0f" method too. See
/// Patch_SpitterDamage for the crash this caused. Never detour a trivial
/// il2cpp method.
///
/// Instead we redirect only this method's own pointers, not the shared body:
///  - the MethodInfo's methodPointer, which every interop call goes through.
///  - the class vtable slots that use this MethodInfo, for native interface
///    calls.
/// Native direct calls to the folded body aren't covered, but vanilla never
/// direct-calls GetHealthRel on a spitter. Sentry legacy detection now goes
/// through managed code (Fix_SpitterSentryTarget), so the vtable rewrite is
/// just a backup and the "0 slots rewritten" warning is harmless.
///
/// The thunk is called from native code, so it must never throw or call back
/// into il2cpp. It only looks up SpitterKillManager's pointer map (Boehm GC
/// doesn't move objects, so raw pointers are stable keys) and returns 0 for
/// anything unknown.
///
/// Install validates everything before writing any pointer, so a failure
/// leaves vanilla behaviour.
/// </summary>
internal static unsafe class Fix_SpitterHealthRel
{
    // Native il2cpp signature for a parameterless instance method: (this, MethodInfo*).
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate float HealthRelFn(IntPtr thisPtr, IntPtr methodInfoPtr);

    // Keeps the delegate alive so its native stub stays valid.
    private static HealthRelFn? _thunk;

    private static bool _warnedThunkFailure;

    /// <summary>True once the redirect is live.</summary>
    internal static bool Installed { get; private set; }

    /// <summary>
    /// Installs the redirect. Called once from Plugin.Load.
    /// </summary>
    internal static void Install()
    {
        if (Installed)
            return;

        try
        {
            var klass = Il2CppClassPointerStore<global::InfectionSpitterDamage>.NativeClassPtr;
            if (klass == IntPtr.Zero)
            {
                WarnAborted("class pointer unavailable");
                return;
            }

            // Force class init so the vtable is built before we read it.
            IL2CPP.il2cpp_runtime_class_init(klass);

            var methodPtr = IL2CPP.il2cpp_class_get_method_from_name(klass, "GetHealthRel", 0);
            if (methodPtr == IntPtr.Zero)
            {
                WarnAborted("GetHealthRel not found on InfectionSpitterDamage");
                return;
            }

            var method = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodPtr);

            // Check everything a game update could change before writing anything.
            var name = Marshal.PtrToStringAnsi(method.Name);
            if (name != "GetHealthRel")
            {
                WarnAborted($"resolved method is named '{name}'");
                return;
            }

            if (method.ParametersCount != 0)
            {
                WarnAborted($"unexpected parameter count {method.ParametersCount}");
                return;
            }

            var returnType = IL2CPP.il2cpp_method_get_return_type(methodPtr);
            var returnTypeName = returnType != IntPtr.Zero
                ? Marshal.PtrToStringAnsi(IL2CPP.il2cpp_type_get_name(returnType))
                : null;
            if (returnTypeName != "System.Single")
            {
                WarnAborted($"unexpected return type '{returnTypeName}'");
                return;
            }

            // Scan phase (may throw, nothing written yet). Find the vtable slots
            // backed by this MethodInfo. Slots using the same folded body through
            // other MethodInfos are left alone.
            var klassStruct = UnityVersionHandler.Wrap((Il2CppClass*)klass);
            var vtable = (VirtualInvokeData*)klassStruct.VTable;
            int vtableCount = klassStruct.VtableCount;
            var slots = new List<int>();

            if (vtable != null)
            {
                for (var i = 0; i < vtableCount; i++)
                {
                    if ((IntPtr)vtable[i].method == methodPtr)
                        slots.Add(i);
                }
            }

            var originalBody = method.MethodPointer;

            _thunk = HealthRelThunk;
            var thunkPtr = Marshal.GetFunctionPointerForDelegate(_thunk);

            // Write phase (raw pointer stores, cannot throw).
            foreach (var slot in slots)
                vtable![slot].methodPtr = thunkPtr;
            method.MethodPointer = thunkPtr;

            Installed = true;

            Plugin.Logger.LogDebug(
                $"[SpitterHealthRel] GetHealthRel redirected (original body 0x{originalBody:X}, " +
                $"{slots.Count} vtable slot(s) of {vtableCount} rewritten)");

            if (slots.Count == 0)
            {
                // Interop calls (EWC) still work via the MethodInfo write.
                Plugin.Logger.LogWarning(
                    "[SpitterHealthRel] No vtable slot referenced GetHealthRel's MethodInfo — native " +
                    "interface dispatch keeps the vanilla 0 (managed/interop callers are still redirected)");
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning(
                $"[SpitterHealthRel] Install failed, spitters keep the vanilla GetHealthRel() = 0 " +
                $"(EWC projectiles/DoTs will ignore spitters): {ex}");
        }
    }

    private static void WarnAborted(string reason)
    {
        Plugin.Logger.LogWarning(
            $"[SpitterHealthRel] Install aborted ({reason}), spitters keep the vanilla " +
            "GetHealthRel() = 0 (EWC projectiles/DoTs will ignore spitters)");
    }

    /// <summary>
    /// The new GetHealthRel body. Called from native code, so it must never throw.
    /// </summary>
    private static float HealthRelThunk(IntPtr thisPtr, IntPtr methodInfoPtr)
    {
        try
        {
            return SpitterKillManager.GetHealthRelForDamagePtr(thisPtr);
        }
        catch (Exception ex)
        {
            WarnThunkOnce(ex);
            return 0f;
        }
    }

    private static void WarnThunkOnce(Exception ex)
    {
        if (_warnedThunkFailure)
            return;

        _warnedThunkFailure = true;

        try
        {
            Plugin.Logger.LogWarning(
                $"[SpitterHealthRel] Health lookup failed, reporting vanilla 0: {ex.Message}");
        }
        catch
        {
            // Never let anything escape into native code.
        }
    }

    /// <summary>
    /// Logs GetHealthRel for one spitter per level, through the same interop
    /// path EWC uses, to show the redirect works.
    /// </summary>
    internal static void LogSmokeCheck(global::InfectionSpitterDamage damage)
    {
        if (!Installed)
            return;

        try
        {
            Plugin.Logger.LogDebug(
                $"[SpitterHealthRel] Smoke check: GetHealthRel() = {damage.GetHealthRel()} " +
                "(expected > 0 for a live spitter)");
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogWarning($"[SpitterHealthRel] Smoke check failed: {ex.Message}");
        }
    }
}
