using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static VroidStudioMcp.Interop;
using static VroidStudioMcp.VroidState;

namespace VroidStudioMcp;

public static class VrmExport
{
    public const string Extension = ".vrm";
    public const string Version10 = "1.0";
    public const string Version0x = "0.0";
    public const int MaxTextLength = 256;

    private const string ExporterUtilType = "VRoidStudio.Exporter.VRoidStudioExportUtil";
    private const string ExportScreenType = "VRoid.Studio.VRMExportScreen.ViewModel";

    public static readonly string[] Versions = { Version10, Version0x };

    public static bool HasVrmExtension(string path) =>
        path != null && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && path.Length > Extension.Length;

    public static bool IsPlainText(string text) =>
        text.Length <= MaxTextLength && !text.Any(char.IsControl);

    public static object PhotoBooth() => Get(_editRootVm, "obsoleteLegacyPhotoBoothViewModel");

    public static bool IsExportScreenOpen() => TypeName(ActiveScreen()) == ExportScreenType;

    public static bool IsExportScreenReady(object photoBooth)
    {
        if (photoBooth == null) return false;
        if (!(Get(photoBooth, "IsSelectedMode") is bool selected) || !selected) return false;
        if (Get(photoBooth, "_isBlockingUpdateExportPreview") is bool blocking && blocking) return false;
        return Get(photoBooth, "ExportSettings") != null
            && Get(photoBooth, "PreviewAvatar") != null
            && Get(photoBooth, "_umaGameObject") != null;
    }

    public static bool IsPreviewSettled(object photoBooth) =>
        Get(Get(photoBooth, "PreviewAvatar"), "updatePreviewOptimizationCoroutine") == null;

    public static bool TryBuildMeta(string version, string name, string author, out object meta, out string error)
    {
        meta = null;
        var method = version == Version10 ? "BuildDefaultVRM10MetaData" : "BuildDefaultVRM0MetaData";
        if (!TryInvokeStatic(FindType(ExporterUtilType), method, out meta, out error) || meta == null)
        {
            error = $"cannot build default metadata: {error ?? "engine returned null"}";
            return false;
        }
        return version == Version10 ? FillMeta10(meta, name, author, out error) : FillMeta0x(meta, name, author, out error);
    }

    private static bool FillMeta10(object meta, string name, string author, out string error)
    {
        error = null;
        if (name != null && !Set(meta, "Name", name)) { error = "cannot set the avatar name"; return false; }
        if (author == null) return true;
        var authors = Get(meta, "Authors");
        if (authors == null) { error = "metadata has no authors list"; return false; }
        if (!TryInvoke(authors, "Clear", out _, out error)) { error = $"cannot reset authors: {error}"; return false; }
        if (!TryInvoke(authors, "Add", out _, out error, author)) { error = $"cannot set the author: {error}"; return false; }
        return true;
    }

    private static bool FillMeta0x(object meta, string name, string author, out string error)
    {
        error = null;
        if (name != null && !Set(meta, "title", name)) { error = "cannot set the avatar name"; return false; }
        if (author != null && !Set(meta, "author", author)) { error = "cannot set the author"; return false; }
        return true;
    }

    public static bool TryBeginExport(object photoBooth, string version, object meta, string dosPath,
        out Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool> completion, out string error)
    {
        completion = new Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool>();
        var method = version == Version10 ? "OnVRM1SettingChanged" : "OnVRMSettingChanged";
        if (TryInvoke(photoBooth, method, out _, out error, meta, dosPath, completion)) return true;
        error = $"the engine refused the export: {error}";
        return false;
    }

    public static bool IsCompleted(Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool> completion) =>
        Get(completion.Task, "IsCompleted") is bool done && done;

    public static string FailureOf(Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool> completion)
    {
        var task = completion.Task;
        if (!IsCompleted(completion)) return "the export did not finish in time";
        if (Get(task, "IsCanceled") is bool canceled && canceled) return "the export was canceled";
        if (Get(task, "IsFaulted") is bool faulted && faulted)
            return Get(Get(task, "Exception"), "Message") as string ?? "the export failed";
        if (Get(task, "Result") is bool ok && !ok) return "the engine reported that the export failed";
        return null;
    }

    public static object ScreenNavigation() => Get(Get(_editRootVm, "GlobalBus"), "ScreenNavigation");

    public static object ActiveScreen() => Get(ScreenNavigation(), "ActiveScreen");

    public static bool TryLeaveExportScreen(out string error)
    {
        error = null;
        var navigation = ScreenNavigation();
        var screen = ActiveScreen();
        if (navigation == null || screen == null) { error = "screen navigation is not available"; return false; }
        if (TypeName(screen) != ExportScreenType) { error = "the export screen is not the active screen"; return false; }
        return TryInvoke(navigation, "Pop", out _, out error, screen, true);
    }
}
