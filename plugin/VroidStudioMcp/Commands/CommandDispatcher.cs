using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace VroidStudioMcp;

public sealed class CommandResult { public bool Ok; public object Result; public string Error; }

/// <summary>Transport-agnostic command core: named method + positional args → result (main thread).
/// Thin scheduler/registry; the actual work lives in per-domain <c>Commands/Handlers</c> classes.</summary>
public static class CommandDispatcher
{
    public sealed class Context { public string Method; public string[] Args; public object Result; public string Error; }
    private sealed class Pending { public Context Ctx; public IEnumerator Routine; public TaskCompletionSource<CommandResult> Tcs; }

    private static readonly ConcurrentQueue<Pending> Queue = new();
    // Number of commands waiting behind the in-flight one (read by MCP `status`, out of queue).
    public static int QueueDepth => Queue.Count;
    private static readonly Dictionary<string, Func<Context, IEnumerator>> Handlers = BuildHandlers();
    private static Pending _current;
    private static CoroutineDriver _driver;
    // In-flight command, for a background watchdog and for MCP `ping` (which is answered without the
    // main-thread queue, so it can still report why the editor is unresponsive).
    private static volatile string _currentMethod;
    private static DateTime _currentStarted;

    public static bool TryGetInFlight(out string method, out double seconds)
    {
        method = _currentMethod;
        seconds = method == null ? 0 : (DateTime.UtcNow - _currentStarted).TotalSeconds;
        return method != null;
    }

    /// <summary>Background thread: logs when a command has been in flight too long, so a wedged
    /// main thread is attributable to a specific command in LogOutput.log.</summary>
    public static void WatchdogLoop()
    {
        while (true)
        {
            System.Threading.Thread.Sleep(5000);
            try
            {
                if (TryGetInFlight(out var m, out var s) && s >= 15)
                    PluginLog.LogError($"[watchdog] command '{m}' in flight for {s:F0}s (main thread may be stuck)");
            }
            catch { }
        }
    }

    // Commands that operate on the currently edited model. Rejected up front when no model is open
    // (`_inEdit` false) so a stale edit-root/VM from a previous session is never touched - e.g. a
    // pathless `save` at the model select used to invoke the engine's Save on a stale VM.
    private static readonly HashSet<string> EditRequired = new()
    {
        "save", "categories", "enter", "presets", "presets_full", "select_preset",
        "body_height", "set_param", "set_params", "label_set", "preset_preview_list", "preset_preview_range",
        "camera", "screenshot",
        "haircustom", "create_custom_preset",
        "import_custom_preset", "export_custom_preset", "export_vrm", "clear_slot",
        "hair_material", "hair_geometry", "hair_material_source", "iris_texture", "skin_texture", "eyelid_texture",
    };

    private const int MaxQueuedCommands = 16;

    private static readonly HashSet<string> DevCommands = new()
    {
        "test", "settingsprobe", "settingsdump", "settingsstate", "settingstoggle", "settingsedit",
        "uiscreenshot", "i18ndump", "i18nreload", "i18nlang", "renderprobe", "rendermaasa", "renderscale",
        "haircustom", "hook", "unhook", "hooks", "memstat", "memclear", "memgc",
    };

    public static bool IsKnownMethod(string method)
        => !string.IsNullOrEmpty(method) && Handlers.ContainsKey(method.ToLowerInvariant());

    private static Task<CommandResult> Refuse(string error)
        => Task.FromResult(new CommandResult { Ok = false, Error = error });

    private const int CallerTimeoutSeconds = 900;

    public static CommandResult Run(string method, string[] args)
    {
        var task = Submit(method, args);
        if (task.Wait(TimeSpan.FromSeconds(CallerTimeoutSeconds))) return task.Result;
        return new CommandResult { Ok = false, Error = $"{method}: still running after {CallerTimeoutSeconds} s; this connection was released, the command continues in the editor (check state)" };
    }

    public static Task<CommandResult> Submit(string method, string[] args)
    {
        var name = (method ?? "").ToLowerInvariant();
        if (name == "ping") return Task.FromResult(new CommandResult { Ok = true, Result = "pong" });
        if (DevCommands.Contains(name) && !ServerSettings.DevTools)
            return Refuse($"{name} is a development command; set dev_tools to true in the servers config to use it");
        if (Queue.Count >= MaxQueuedCommands)
            return Refuse($"busy: {Queue.Count} commands are waiting (running: {_currentMethod ?? "none"}); retry shortly");
        var tcs = new TaskCompletionSource<CommandResult>();
        Queue.Enqueue(new Pending { Ctx = new Context { Method = (method ?? "").ToLowerInvariant(), Args = args ?? Array.Empty<string>() }, Tcs = tcs });
        return tcs.Task;
    }

    public static void Tick()
    {
        ExportHandlers.CollectAbandoned();
        if (_current == null)
        {
            if (!Queue.TryDequeue(out _current)) return;
            _currentMethod = _current.Ctx.Method;
            _currentStarted = DateTime.UtcNow;
            if (_current.Ctx.Method.Length == 0) _current.Ctx.Error = "empty method";
            else if (EditRequired.Contains(_current.Ctx.Method) && !VroidState._inEdit)
                _current.Ctx.Error = $"{_current.Ctx.Method}: no model open; call open or create first";
            else if (Handlers.TryGetValue(_current.Ctx.Method, out var handler))
            {
                try { _current.Routine = handler(_current.Ctx); } catch (Exception e) { _current.Ctx.Error = e.Message; }
            }
            else _current.Ctx.Error = $"unknown method '{_current.Ctx.Method}'";
            _driver = new CoroutineDriver();
            _driver.Start(Wrap(_current));
        }
        _driver.Tick();
        if (!_driver.Running)
        {
            if (_current.Ctx.Error == null && _driver.LastError != null) _current.Ctx.Error = _driver.LastError.Message;
            _current.Tcs.SetResult(new CommandResult { Ok = _current.Ctx.Error == null, Result = _current.Ctx.Result, Error = _current.Ctx.Error });
            _current = null;
            _currentMethod = null;
        }
    }

    private static IEnumerator Wrap(Pending pending) => pending.Routine ?? CommandUtil.Done();

    // Coroutine primitives re-exposed for the scheduler's own tests (see TimeScaleFuzzTest).
    internal static IEnumerator WaitUntil(Func<bool> condition, float timeoutSeconds) => CommandUtil.WaitUntil(condition, timeoutSeconds);
    internal static IEnumerator Pause(float seconds) => CommandUtil.Pause(seconds);

    // ---------------- handler registry ----------------
    private static Dictionary<string, Func<Context, IEnumerator>> BuildHandlers() => new()
    {
        ["ping"] = ctx => { ctx.Result = "pong"; return CommandUtil.Done(); },
        ["state"] = SessionHandlers.State,
        ["hair_material"] = HairMaterialHandlers.Run,
        ["hair_geometry"] = HairGeometryHandlers.Run,
        ["hair_material_source"] = HairMaterialSourceHandlers.Run,
        ["iris_texture"] = IrisTextureHandlers.Run,
        ["skin_texture"] = SkinTextureHandlers.Run,
        ["eyelid_texture"] = EyelidTextureHandlers.Run,
        ["sections"] = ctx => { ctx.Result = Sections.SectionList(); return CommandUtil.Done(); },
        ["open"] = SessionHandlers.Open,
        ["create"] = SessionHandlers.Create,
        ["test"] = SessionHandlers.Test,
        ["camera"] = CameraHandlers.Camera,
        ["screenshot"] = ScreenshotHandlers.Screenshot,
        ["save"] = SessionHandlers.Save,
        ["exit"] = SessionHandlers.Exit,
        ["main_menu"] = SessionHandlers.MainMenu,
        ["categories"] = CategoryHandlers.List,
        ["enter"] = CategoryHandlers.Enter,
        ["presets"] = PresetHandlers.List,
        ["presets_full"] = PresetHandlers.ListFull,
        ["preset_preview_list"] = PresetHandlers.PreviewList,
        ["preset_preview_range"] = PresetHandlers.PreviewRange,
        ["select_preset"] = PresetHandlers.Select,
        ["set_param"] = ParamHandlers.Set,
        ["set_params"] = ParamHandlers.SetMany,
        ["body_height"] = BodyHandlers.Height,
        ["labels"] = LabelHandlers.Labels,
        ["label_set"] = LabelHandlers.LabelSet,
        ["settingsprobe"] = SettingsHandlers.Probe,
        ["settingsdump"] = SettingsHandlers.Dump,
        ["settingsstate"] = SettingsHandlers.State,
        ["settingstoggle"] = SettingsHandlers.Toggle,
        ["settingsedit"] = SettingsHandlers.Edit,
        ["uiscreenshot"] = ScreenshotHandlers.UiScreenshot,
        ["i18ndump"] = I18nHandlers.Dump,
        ["i18nreload"] = I18nHandlers.Reload,
        ["i18nlang"] = I18nHandlers.Lang,
        ["renderprobe"] = RenderHandlers.Probe,
        ["rendermaasa"] = RenderHandlers.Msaa,
        ["renderscale"] = RenderHandlers.Scale,
        ["haircustom"] = PresetHandlers.Custom,
        ["create_custom_preset"] = PresetHandlers.CreateCustom,
        ["import_custom_preset"] = CustomItemHandlers.Import,
        ["export_custom_preset"] = CustomItemHandlers.Export,
        ["export_vrm"] = ExportHandlers.ExportVrm,
        ["clear_slot"] = PresetHandlers.ClearSlot,
        ["hook"] = DebugHandlers.Hook,
        ["unhook"] = DebugHandlers.Unhook,
        ["hooks"] = DebugHandlers.HooksList,
        ["memstat"] = DebugHandlers.MemStat,
        ["memclear"] = DebugHandlers.MemClear,
        ["memgc"] = DebugHandlers.MemGc,
    };

    // Test hooks: run a core handler directly on the calling coroutine (no dispatcher queue).
    public static IEnumerator TestCreate(Context ctx) => SessionHandlers.Create(ctx);
    public static IEnumerator TestPreviewList(Context ctx) => PresetHandlers.PreviewList(ctx);
    public static IEnumerator TestPreviewRange(Context ctx) => PresetHandlers.PreviewRange(ctx);
    public static IEnumerator TestSetParam(Context ctx) => ParamHandlers.Set(ctx);
    public static IEnumerator TestEnter(Context ctx) => CategoryHandlers.Enter(ctx);
    public static IEnumerator TestSelectPreset(Context ctx) => PresetHandlers.Select(ctx);

    /// <summary>Test context for <see cref="TestRun"/>.</summary>
    public static Context TestContext(string method, params string[] args)
        => new() { Method = method, Args = args ?? Array.Empty<string>() };

    /// <summary>Test hook: run ANY registered handler directly on the calling coroutine (no dispatcher
    /// queue, no EditRequired guard), so an in-plugin test can drive the public command surface.</summary>
    public static IEnumerator TestRun(Context ctx)
    {
        ctx.Method = (ctx.Method ?? "").ToLowerInvariant();
        return Handlers.TryGetValue(ctx.Method, out var handler) ? handler(ctx) : CommandUtil.Done();
    }
}
