using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using static VroidStudioMcp.Interop;

namespace VroidStudioMcp;

public static class ExportHandlers
{
    private const string Usage = "usage: export_vrm <path.vrm> [version=1.0|0.0] [name] [author] [overwrite=true|false]";
    private const float EnterTimeoutSeconds = 60f;
    private const float ExportTimeoutSeconds = 240f;
    private const float SettleSeconds = 0.5f;
    private const float ScreenCloseSeconds = 5f;
    private const float ScreenPollSeconds = 0.25f;
    private const float ModelRebuildSeconds = 60f;

    private static Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool> _runningCompletion;
    private static string _runningStaging;
    private static DateTime _runningSince;
    private static bool _runningCallerGaveUp;
    private static readonly List<(Il2CppSystem.Threading.Tasks.TaskCompletionSource<bool> Completion, string Staging, DateTime Since)> Abandoned = new();
    private const double AbandonedHoldSeconds = 1800.0;

    public static void CollectAbandoned()
    {
        if (_runningCallerGaveUp && VrmExport.IsCompleted(_runningCompletion)) ClearRunning(deleteStaging: true);
        for (int i = Abandoned.Count - 1; i >= 0; i--)
        {
            var entry = Abandoned[i];
            var finished = VrmExport.IsCompleted(entry.Completion);
            var expired = (DateTime.UtcNow - entry.Since).TotalSeconds > AbandonedHoldSeconds;
            if (!finished && !expired) continue;
            DeleteQuietly(entry.Staging);
            Abandoned.RemoveAt(i);
        }
    }

    private static bool IsEngineStillExporting()
    {
        CollectAbandoned();
        return Abandoned.Count > 0;
    }

    private const double LockCeilingSeconds = ExportTimeoutSeconds + 180.0;

    private static bool IsPreviousExportRunning()
    {
        if (_runningCompletion != null)
        {
            var finished = VrmExport.IsCompleted(_runningCompletion);
            var beyondCeiling = (DateTime.UtcNow - _runningSince).TotalSeconds > LockCeilingSeconds;
            if (!finished && !beyondCeiling) return true;
            if (!finished) Abandoned.Add((_runningCompletion, _runningStaging, _runningSince));
            ClearRunning(deleteStaging: finished);
        }
        return IsEngineStillExporting();
    }

    private static void ClearRunning(bool deleteStaging)
    {
        if (deleteStaging) DeleteQuietly(_runningStaging);
        _runningCompletion = null;
        _runningStaging = null;
        _runningCallerGaveUp = false;
    }

    private static void DeleteQuietly(string dosPath)
    {
        try { if (dosPath != null && File.Exists(dosPath)) File.Delete(dosPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static IEnumerator ExportVrm(CommandDispatcher.Context ctx)
    {
        var path = CommandUtil.Arg(ctx, 0);
        if (string.IsNullOrEmpty(path)) { ctx.Error = Usage; yield break; }
        if (!VrmExport.HasVrmExtension(path)) { ctx.Error = $"export_vrm: '{path}' must end in {VrmExport.Extension}"; yield break; }

        var version = VrmExport.Version10;
        var versionArg = CommandUtil.Arg(ctx, 1);
        if (!string.IsNullOrEmpty(versionArg))
        {
            if (!ArgParse.Choice(versionArg, "version", out var versionIndex, out var versionError, VrmExport.Versions))
            { ctx.Error = $"export_vrm: {versionError}"; yield break; }
            version = VrmExport.Versions[versionIndex];
        }

        var name = CommandUtil.Arg(ctx, 2);
        var author = CommandUtil.Arg(ctx, 3);
        if (name != null && !VrmExport.IsPlainText(name))
        { ctx.Error = $"export_vrm: 'name' must be plain text up to {VrmExport.MaxTextLength} characters"; yield break; }
        if (author != null && !VrmExport.IsPlainText(author))
        { ctx.Error = $"export_vrm: 'author' must be plain text up to {VrmExport.MaxTextLength} characters"; yield break; }

        var overwrite = false;
        var overwriteArg = CommandUtil.Arg(ctx, 4);
        if (!string.IsNullOrEmpty(overwriteArg)
            && !ArgParse.Flag(overwriteArg, "overwrite", out overwrite, out var overwriteError, ("true", true), ("false", false)))
        { ctx.Error = $"export_vrm: {overwriteError}"; yield break; }

        if (!SafePaths.TryResolve(path, out var win, out var pathError)) { ctx.Error = $"export_vrm: {pathError}"; yield break; }
        if (!Directory.Exists(Path.GetDirectoryName(win)))
        { ctx.Error = $"export_vrm: parent directory does not exist: {WinePaths.ToHost(Path.GetDirectoryName(win))}"; yield break; }
        if (Directory.Exists(win)) { ctx.Error = $"export_vrm: '{path}' is a directory"; yield break; }
        if (!overwrite && File.Exists(win))
        { ctx.Error = $"export_vrm: file exists (pass overwrite=true to replace it): {path}"; yield break; }

        if (!SafePaths.TryRefuseLinkedTarget(win, out var linkError)) { ctx.Error = $"export_vrm: {linkError}"; yield break; }
        if (IsPreviousExportRunning())
        { ctx.Error = "export_vrm: an earlier export is still running; wait for it to finish"; yield break; }

        var photoBooth = VrmExport.PhotoBooth();
        if (photoBooth == null) { ctx.Error = "export_vrm: the export view model is not available"; yield break; }

        if (!VrmExport.IsExportScreenOpen())
        {
            Invoke(VroidState._editRootVm, "EnterToVRMExport");
            yield return WaitForScreen(true, EnterTimeoutSeconds);
            if (!VrmExport.IsExportScreenOpen()) { ctx.Error = "export_vrm: the export screen did not open"; yield break; }
        }
        yield return CommandUtil.WaitUntil(() => VrmExport.IsExportScreenReady(photoBooth), EnterTimeoutSeconds);
        if (!VrmExport.IsExportScreenReady(photoBooth)) { ctx.Error = "export_vrm: the export screen did not become ready"; yield break; }
        yield return CommandUtil.WaitUntil(() => VrmExport.IsPreviewSettled(photoBooth), EnterTimeoutSeconds);
        yield return CommandUtil.Pause(SettleSeconds);

        string failure = null;
        if (!VrmExport.TryBuildMeta(version, name, author, out var meta, out failure))
        {
            yield return LeaveQuietly();
            ctx.Error = $"export_vrm: {failure}";
            yield break;
        }
        if (!overwrite && File.Exists(win))
        {
            yield return LeaveQuietly();
            ctx.Error = $"export_vrm: file appeared during the export setup (pass overwrite=true to replace it): {path}";
            yield break;
        }
        var staging = SafePaths.StagingSibling(win);
        if (!VrmExport.TryBeginExport(photoBooth, version, meta, staging, out var completion, out failure))
        {
            DeleteQuietly(staging);
            yield return LeaveQuietly();
            ctx.Error = $"export_vrm: {failure}";
            yield break;
        }
        _runningCompletion = completion;
        _runningStaging = staging;
        _runningSince = DateTime.UtcNow;
        _runningCallerGaveUp = false;
        yield return CommandUtil.WaitUntil(() => VrmExport.IsCompleted(completion), ExportTimeoutSeconds);
        if (!VrmExport.IsCompleted(completion))
        {
            _runningCallerGaveUp = true;
            ctx.Error = $"export_vrm: the export did not finish within {ExportTimeoutSeconds:0} s and is still running; its output is discarded. The export screen stays open until it ends; do not start another export meanwhile";
            yield break;
        }
        ClearRunning(deleteStaging: false);
        failure = VrmExport.FailureOf(completion);

        long bytes = 0;
        if (failure == null)
        {
            if (!File.Exists(staging) || new FileInfo(staging).Length == 0) failure = "the engine reported success but wrote no file";
            else
            {
                try
                {
                    SafePaths.Commit(staging, win, overwrite);
                    bytes = new FileInfo(win).Length;
                }
                catch (IOException e) { failure = $"could not place the exported file: {e.Message}"; }
                catch (UnauthorizedAccessException e) { failure = $"could not place the exported file: {e.Message}"; }
            }
        }
        DeleteQuietly(staging);

        yield return WaitForScreen(false, ScreenCloseSeconds);
        string leaveFailure = null;
        if (VrmExport.IsExportScreenOpen())
        {
            leaveFailure = LeaveFailure();
            yield return WaitForScreen(false, EnterTimeoutSeconds);
        }
        if (failure != null) { ctx.Error = $"export_vrm: {failure}"; yield break; }
        if (VrmExport.IsExportScreenOpen())
        { ctx.Error = $"export_vrm: exported {bytes} bytes but could not leave the export screen: {leaveFailure}"; yield break; }

        yield return CommandUtil.WaitUntil(() => !VroidState._modelUpdating, ModelRebuildSeconds);
        ctx.Result = new Dictionary<string, object>
        {
            ["exported"] = true,
            ["path"] = WinePaths.ToHost(win),
            ["version"] = version,
            ["name"] = name,
            ["author"] = author,
            ["bytes"] = bytes,
        };
    }

    private static IEnumerator WaitForScreen(bool open, float timeoutSeconds)
    {
        float waited = 0f;
        while (VrmExport.IsExportScreenOpen() != open && waited < timeoutSeconds)
        {
            yield return CommandUtil.Pause(ScreenPollSeconds);
            waited += ScreenPollSeconds;
        }
    }

    private static string LeaveFailure() => VrmExport.TryLeaveExportScreen(out var error) ? null : error;

    private static IEnumerator LeaveQuietly()
    {
        LeaveFailure();
        yield return CommandUtil.Pause(SettleSeconds);
    }
}
