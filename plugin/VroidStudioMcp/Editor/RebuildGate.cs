using System;
using static VroidStudioMcp.Interop;

namespace VroidStudioMcp;

public static class RebuildGate
{
    private const string UpdaterType = "VRoid.Studio.Component.VRoidCoreModelUpdater";

    public static object FindUpdater()
    {
        var behaviours = UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.MonoBehaviour>();
        if (behaviours == null) return null;
        for (int i = 0; i < behaviours.Length; i++)
        {
            var behaviour = behaviours[i];
            if (behaviour != null && NativeClassName(behaviour.Pointer) == UpdaterType) return behaviour;
        }
        return null;
    }

    public static bool TryHold(out object updater, out bool wasEnabled)
    {
        updater = FindUpdater();
        wasEnabled = updater != null && Get(updater, "enabled") is true;
        return updater != null && wasEnabled && Set(updater, "enabled", false);
    }

    public static void Release(object updater, bool wasEnabled)
    {
        if (updater != null && wasEnabled) Set(updater, "enabled", true);
    }
}
