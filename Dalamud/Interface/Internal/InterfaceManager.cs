using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Game.ClientState;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Hooking;
using Dalamud.Hooking.Internal;
using Dalamud.Hooking.WndProcHook;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.ImGuiBackend.Delegates;
using Dalamud.Interface.ImGuiNotification.Internal;
using Dalamud.Interface.Internal.Asserts;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.ManagedFontAtlas.Internals;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.Windowing.Persistence;
using Dalamud.IoC.Internal;
using Dalamud.Logging.Internal;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using Dalamud.Utility.Timing;

using JetBrains.Annotations;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

using CSFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

using DWMWINDOWATTRIBUTE = Windows.Win32.Graphics.Dwm.DWMWINDOWATTRIBUTE;

namespace Dalamud.Interface.Internal;

/// <summary>
/// This class manages interaction with the ImGui interface.
/// </summary>
[ServiceManager.EarlyLoadedService]
[InherentDependency<WindowSystemPersistence>] // Used by window system windows to restore state from the configuration
internal partial class InterfaceManager : IInternalAsyncDisposableService
{
    /// <summary>
    /// The default font size, in points.
    /// </summary>
    public const float DefaultFontSizePt = 12.0f;

    /// <summary>
    /// The default font size, in pixels.
    /// </summary>
    public const float DefaultFontSizePx = (DefaultFontSizePt * 4.0f) / 3.0f;

    private static readonly ModuleLog Log = ModuleLog.Create<InterfaceManager>();

    // Keep resources whose disposal was requested during UI construction alive across repeated presentations.
    // PostCopy promotes pending cleanup into a batch that runs after the following snapshot capture.
    private readonly ConcurrentQueue<Retirement> pendingRetireQueue = new();
    private readonly List<Retirement> frameRetireActions = [];

    [ServiceManager.ServiceDependency]
    private readonly DalamudConfiguration dalamudConfiguration = Service<DalamudConfiguration>.Get();

    [ServiceManager.ServiceDependency]
    private readonly Framework framework = Service<Framework>.Get();

    [ServiceManager.ServiceDependency]
    private readonly ClientState clientState = Service<ClientState>.Get();

    // Retain shared hook infrastructure until interface hooks have been disposed.
    [ServiceManager.ServiceDependency]
    [UsedImplicitly]
    private readonly HookManager hookManager = Service<HookManager>.Get();

    [ServiceManager.ServiceDependency]
    private readonly WndProcHookManager wndProcHookManager = Service<WndProcHookManager>.Get();

    private readonly ConcurrentQueue<Action> runBeforeImGuiRender = new();
    private readonly ConcurrentQueue<Action> runAfterImGuiRender = new();
    private readonly Lock renderDalamudLock = new();
    private readonly InterfaceCallbackLifetime callbackLifetime = new();

    // Serialize hook setup, shared cleanup, and display-target release.
    private readonly Lock hookCleanupLock = new();

    private readonly AssertHandler assertHandler = new();
    private readonly GamepadAutoExit gamepadAutoExit = new();

    private Task? hookCleanupTask;
    private int renderDepth;
    private bool servicingDisplayQueues;
    private IWin32Backend? backend;
    private volatile FrameTimingSource frameTimingOverlaySource;
    // Recursive presentation locks allow reentry, so construction needs a separate guard.
    private bool isInitializingBackend;

    // NvPresent participation controls automatic D3D11 protection; it does not report the driver setting.
    private bool isSmoothMotionDetected;

    private Hook<SetCursorDelegate>? setCursorHook;
    private Hook<PresentDelegate>? kernelDeviceSwapchainPresentHook;
    private ReShadeAddonInterface? reShadeAddonInterface;

    // Late detour entries must forward without touching a disposed hook or its freed trampoline.
    // Bytecode hooks use the restored target; vtable/import hooks retain the original function.
    private SetCursorDelegate? setCursorFallback;
    private PresentDelegate? kernelDeviceSwapchainPresentFallback;

    private IFontAtlas? dalamudAtlas;
    private ILockedImFont? defaultFontResourceLock;

    // can't access imgui IO before first present call
    private HWND gameWindowHandle;
    private bool lastWantCapture;
    private bool isOverrideGameCursor = true;

    [ServiceManager.ServiceConstructor]
    private InterfaceManager()
    {
        this.framework.Update += this.FrameworkOnUpdate;
        this.clientState.Login += this.OnLogin;
    }

    // Client::Graphics::Kernel::SwapChain::Present owns one publication and its chosen drawing route.
    private delegate void PresentDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint SetCursorDelegate(nint hCursor);

    /// <summary>
    /// This event gets called each frame to facilitate ImGui drawing.
    /// </summary>
    public event ImGuiBuildUiDelegate? Draw;

    /// <summary>
    /// This event gets called when ResizeBuffers is called.
    /// </summary>
    public event Action? ResizeBuffers;

    /// <summary>
    /// Gets or sets an action that is executed right after fonts are rebuilt.
    /// </summary>
    public event Action? AfterBuildFonts;

    /// <summary>
    /// Invoked when the default global scale used by ImGui has been changed through Dalamud.
    /// </summary>
    /// <remarks> Fonts will generally not have finished rebuilding when this is invoked, so if you need to access the font you should subscribe to <seealso cref="DefaultFontHandle"/>.ImFontChanged instead.</remarks>
    public event Action? DefaultGlobalScaleChanged;

    /// <summary>
    /// Invoked when the default font used by ImGui has been changed through Dalamud.
    /// </summary>
    /// <remarks> Fonts will generally not have finished rebuilding when this is invoked, so if you need to access the font you should subscribe to <seealso cref="DefaultFontHandle"/>.ImFontChanged instead.</remarks>
    public event Action? DefaultFontChanged;

    /// <summary>
    /// Invoked when either the currently chosen style in Dalamud or a style or color variable within the currently chosen style has been changed through Dalamud.
    /// </summary>
    public event Action? DefaultStyleChanged;

    /// <summary>Raised on the game thread when a UI build skips <see cref="Draw"/> dispatch.</summary>
    internal event Action? DrawSuppressed;

    /// <summary>
    /// Gets the default ImGui font.<br />
    /// <strong>Accessing this static property outside of the main thread is dangerous and not supported.</strong>
    /// </summary>
    public static ImFontPtr DefaultFont =>
        WhenFontsReady().DefaultFontHandle!.LockUntilPostFrame().OrElse(ImGui.GetIO().FontDefault);

    /// <summary>
    /// Gets an included FontAwesome icon font.<br />
    /// <strong>Accessing this static property outside of the main thread is dangerous and not supported.</strong>
    /// </summary>
    public static ImFontPtr IconFont =>
        WhenFontsReady().IconFontHandle!.LockUntilPostFrame().OrElse(ImGui.GetIO().FontDefault);

    /// <summary>
    /// Gets an included FontAwesome icon font with fixed width.
    /// <strong>Accessing this static property outside of the main thread is dangerous and not supported.</strong>
    /// </summary>
    public static ImFontPtr IconFontFixedWidth =>
        WhenFontsReady().IconFontFixedWidthHandle!.LockUntilPostFrame().OrElse(ImGui.GetIO().FontDefault);

    /// <summary>
    /// Gets an included monospaced font.<br />
    /// <strong>Accessing this static property outside of the main thread is dangerous and not supported.</strong>
    /// </summary>
    public static ImFontPtr MonoFont =>
        WhenFontsReady().MonoFontHandle!.LockUntilPostFrame().OrElse(ImGui.GetIO().FontDefault);

    /// <summary>
    /// Gets the default font handle.
    /// </summary>
    public FontHandle? DefaultFontHandle { get; private set; }

    /// <summary>
    /// Gets the icon font handle.
    /// </summary>
    public FontHandle? IconFontHandle { get; private set; }

    /// <summary>
    /// Gets the icon font handle with fixed width.
    /// </summary>
    public FontHandle? IconFontFixedWidthHandle { get; private set; }

    /// <summary>
    /// Gets the mono font handle.
    /// </summary>
    public FontHandle? MonoFontHandle { get; private set; }

    /// <summary>
    /// Gets or sets the pointer to ImGui.IO(), when it was last used.
    /// </summary>
    public ImGuiIOPtr LastImGuiIoPtr { get; set; }

    /// <summary>
    /// Gets the DX11 scene.
    /// </summary>
    public IImGuiBackend? Backend => this.backend;

    /// <summary>
    /// Gets or sets a value indicating whether the game's cursor should be overridden with the ImGui cursor.
    /// </summary>
    public bool OverrideGameCursor
    {
        get => this.backend?.UpdateCursor ?? this.isOverrideGameCursor;
        set
        {
            this.isOverrideGameCursor = value;
            if (this.backend != null)
                this.backend.UpdateCursor = value;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the Dalamud interface ready to use.
    /// </summary>
    public bool IsReady => this.backend != null;

    /// <summary>
    /// Gets or sets a value indicating whether Draw events should be dispatched.
    /// </summary>
    public bool IsDispatchingEvents { get; set; } = true;

    /// <summary>Gets a value indicating whether the calling thread owns the serialized presentation transaction.</summary>
    /// <remarks>
    /// The owner may execute texture work inline, including on worker callbacks.
    /// Other threads must queue it for an admitted presentation.
    /// </remarks>
    public bool IsCurrentThreadInPresent => this.renderDalamudLock.IsHeldByCurrentThread;

    /// <summary>
    /// Gets a value indicating the native handle of the game main window.
    /// </summary>
    public unsafe HWND GameWindowHandle
    {
        get
        {
            if (this.gameWindowHandle == 0)
            {
                var gwh = default(HWND);
                fixed (char* pClass = "FFXIVGAME")
                {
                    while ((gwh = FindWindowExW(default, gwh, pClass, default)) != default)
                    {
                        uint pid;
                        _ = GetWindowThreadProcessId(gwh, &pid);
                        if (pid == Environment.ProcessId && IsWindowVisible(gwh))
                        {
                            this.gameWindowHandle = gwh;
                            break;
                        }
                    }
                }
            }

            return this.gameWindowHandle;
        }
    }

    /// <summary>
    /// Gets the font build task.
    /// </summary>
    public Task FontBuildTask => WhenFontsReady().dalamudAtlas!.BuildTask;

    /// <summary>Gets the number of overlay render attempts.</summary>
    /// <remarks>
    /// Rejected or unready presentations are not counted; failures after readiness checks still count.
    /// The value increases even when Dalamud is hidden via &quot;/xlui hide&quot;.
    /// <see cref="DalamudInterface.FrameCount"/> does not.
    /// </remarks>
    public long CumulativePresentCalls { get; private set; }

    /// <inheritdoc cref="AssertHandler.ShowAsserts"/>
    public bool ShowAsserts
    {
        get => this.assertHandler.ShowAsserts;
        set => this.assertHandler.ShowAsserts = value;
    }

    /// <inheritdoc cref="AssertHandler.EnableVerboseLogging"/>
    public bool EnableVerboseAssertLogging
    {
        get => this.assertHandler.EnableVerboseLogging;
        set => this.assertHandler.EnableVerboseLogging = value;
    }

    /// <summary>Gets the installed overlay callback source, or <see cref="FrameTimingSource.None"/> when unavailable.</summary>
    internal FrameTimingSource FrameTimingOverlaySource => this.frameTimingOverlaySource;

    /// <summary>
    /// Drains interface callbacks and releases resources while allowing the framework thread to progress.
    /// </summary>
    /// <returns>A task that completes once callbacks have returned and interface resources are released.</returns>
    async Task IInternalAsyncDisposableService.DisposeServiceAsync()
    {
        this.clientState.Login -= this.OnLogin;

        // Stop interception on the framework thread, but yield it while worker callbacks return.
        // Their native Present continuations may still need the framework/window thread to make progress.
        await this.framework.RunOnFrameworkThread(this.ClearHooks).ConfigureAwait(false);

        // Secondary windows call the input backend directly, outside the hook callback lifetime.
        // Serialize their teardown with window messages and destroy them on their creating thread.
        await this.framework.RunOnFrameworkThread(this.DisposeInterfaceResources).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets up a deferred invocation of font rebuilding, before the next render frame.
    /// </summary>
    public void RebuildFonts()
    {
        Log.Verbose("[FONT] RebuildFonts() called");
        this.dalamudAtlas?.BuildFontsAsync();
    }

    /// <summary>
    /// Queues an action for frame retirement.
    /// </summary>
    /// <remarks>
    /// May be queued from any thread. During normal frame processing, pending actions are promoted after a
    /// capture and executed after the following capture replaces that snapshot, under snapshot write exclusion.
    /// Resize preserves both batches for live UI construction; shutdown drains them after backend disposal.
    /// Actions must not re-enter snapshot rendering, capture, or resize while write exclusion is held.
    /// This coordinates CPU-side snapshot use; it does not wait for GPU completion or preserve thread affinity.
    /// </remarks>
    /// <param name="action">
    /// The cleanup action to run during retirement.
    /// </param>
    public void DeferUntilFrameRetired(Action action)
    {
        using var request = FrameTimingDetail.Begin(DetailPhase.RetireRequest, DetailGroup.Retirement);
        this.pendingRetireQueue.Enqueue(new(action, request.Id, request.CaptureId));
        request.End();
    }

    /// <summary>
    /// Queues a texture for disposal through <see cref="DeferUntilFrameRetired"/>.
    /// </summary>
    /// <param name="wrap">The texture.</param>
    public void EnqueueDeferredDispose(IDeferredDisposable wrap)
        => this.DeferUntilFrameRetired(wrap.RealDispose);

    /// <summary>
    /// Queues a disposable, such as an <see cref="ILockedImFont"/>, for release through <see cref="DeferUntilFrameRetired"/>.
    /// </summary>
    /// <param name="locked">The disposable.</param>
    public void EnqueueDeferredDispose(IDisposable locked)
        => this.DeferUntilFrameRetired(locked.Dispose);

    /// <summary>Queues an action before the backend render call in a serialized presentation callback.</summary>
    /// <remarks>The action runs on the presentation thread, which may differ from the game thread.</remarks>
    /// <param name="action">The action.</param>
    /// <returns>A <see cref="Task"/> that resolves once <paramref name="action"/> is run.</returns>
    public Task RunBeforeImGuiRender(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enqueue = FrameTimingDetail.Begin(DetailPhase.EnqueueBefore, DetailGroup.Queue);
        // Capture only numeric IDs. The consumer can run on another thread before Enqueue even returns.
        var (request, capture) = (enqueue.Id, enqueue.CaptureId);
        this.runBeforeImGuiRender.Enqueue(
            () =>
            {
                try
                {
                    using var call = FrameTimingDetail.Begin(DetailPhase.ExecuteBefore, DetailGroup.Queue, link: request, linkCapture: capture);
                    action();
                    call.End();
                    tcs.SetResult();
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            });
        enqueue.End();
        return tcs.Task;
    }

    /// <summary>Queues a function before the backend render call in a serialized presentation callback.</summary>
    /// <remarks>The function runs on the presentation thread, which may differ from the game thread.</remarks>
    /// <typeparam name="T">The type of the return value.</typeparam>
    /// <param name="func">The function.</param>
    /// <returns>A <see cref="Task"/> that resolves once <paramref name="func"/> is run.</returns>
    public Task<T> RunBeforeImGuiRender<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enqueue = FrameTimingDetail.Begin(DetailPhase.EnqueueBefore, DetailGroup.Queue);
        var (request, capture) = (enqueue.Id, enqueue.CaptureId);
        this.runBeforeImGuiRender.Enqueue(
            () =>
            {
                try
                {
                    using var call = FrameTimingDetail.Begin(DetailPhase.ExecuteBefore, DetailGroup.Queue, link: request, linkCapture: capture);
                    var result = func();
                    call.End();
                    tcs.SetResult(result);
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            });
        enqueue.End();
        return tcs.Task;
    }

    /// <summary>Queues an action after the backend render call in a serialized presentation callback.</summary>
    /// <remarks>The action runs on the presentation thread, which may differ from the game thread.</remarks>
    /// <param name="action">The action.</param>
    /// <returns>A <see cref="Task"/> that resolves once <paramref name="action"/> is run.</returns>
    public Task RunAfterImGuiRender(Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enqueue = FrameTimingDetail.Begin(DetailPhase.EnqueueAfter, DetailGroup.Queue);
        var (request, capture) = (enqueue.Id, enqueue.CaptureId);
        this.runAfterImGuiRender.Enqueue(
            () =>
            {
                try
                {
                    using var call = FrameTimingDetail.Begin(DetailPhase.ExecuteAfter, DetailGroup.Queue, link: request, linkCapture: capture);
                    action();
                    call.End();
                    tcs.SetResult();
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            });
        enqueue.End();
        return tcs.Task;
    }

    /// <summary>Queues a function after the backend render call in a serialized presentation callback.</summary>
    /// <remarks>The function runs on the presentation thread, which may differ from the game thread.</remarks>
    /// <typeparam name="T">The type of the return value.</typeparam>
    /// <param name="func">The function.</param>
    /// <returns>A <see cref="Task"/> that resolves once <paramref name="func"/> is run.</returns>
    public Task<T> RunAfterImGuiRender<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var enqueue = FrameTimingDetail.Begin(DetailPhase.EnqueueAfter, DetailGroup.Queue);
        var (request, capture) = (enqueue.Id, enqueue.CaptureId);
        this.runAfterImGuiRender.Enqueue(
            () =>
            {
                try
                {
                    using var call = FrameTimingDetail.Begin(DetailPhase.ExecuteAfter, DetailGroup.Queue, link: request, linkCapture: capture);
                    var result = func();
                    call.End();
                    tcs.SetResult(result);
                }
                catch (Exception e)
                {
                    tcs.SetException(e);
                }
            });
        enqueue.End();
        return tcs.Task;
    }

    /// <summary>
    /// Get video memory information.
    /// </summary>
    /// <returns>The currently used video memory, or null if not available.</returns>
    public unsafe (long Used, long Available)? GetD3dMemoryInfo()
    {
        if (this.backend?.DeviceHandle is 0 or null)
            return null;

        using var device = default(ComPtr<IDXGIDevice>);
        using var adapter = default(ComPtr<IDXGIAdapter>);
        using var adapter4 = default(ComPtr<IDXGIAdapter4>);

        if (new ComPtr<IUnknown>((IUnknown*)this.backend.DeviceHandle).As(&device).FAILED)
            return null;

        if (device.Get()->GetAdapter(adapter.GetAddressOf()).FAILED)
            return null;

        if (adapter.As(&adapter4).FAILED)
            return null;

        var vmi = default(DXGI_QUERY_VIDEO_MEMORY_INFO);
        adapter4.Get()->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &vmi);
        return ((long)vmi.CurrentUsage, (long)vmi.CurrentReservation);
    }

    /// <summary>
    /// Applies immersive dark mode to the game window based on the current system theme setting.
    /// </summary>
    internal void SetImmersiveModeFromSystemTheme()
    {
        bool useDark = this.IsSystemInDarkMode();
        this.SetImmersiveMode(useDark);
    }

    /// <summary>
    /// Checks whether the system use dark mode.
    /// </summary>
    /// <returns>Returns true if dark mode is preferred.</returns>
    internal bool IsSystemInDarkMode()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var value = key?.GetValue("AppsUseLightTheme") as int?;
            return value != 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Toggle Windows 11 immersive mode on the game window.
    /// </summary>
    /// <param name="enabled">Value.</param>
    internal unsafe void SetImmersiveMode(bool enabled)
    {
        if (this.GameWindowHandle == 0)
            throw new InvalidOperationException("Game window is not yet ready.");

        var value = enabled ? 1u : 0u;
        global::Windows.Win32.PInvoke.DwmSetWindowAttribute(
            new(new IntPtr(this.GameWindowHandle.Value)),
            DWMWINDOWATTRIBUTE.DWMWA_USE_IMMERSIVE_DARK_MODE,
            &value,
            sizeof(uint)).ThrowOnFailure();
    }

    /// <summary> Safely invoke <seealso cref="DefaultGlobalScaleChanged"/>. </summary>
    internal void InvokeGlobalScaleChanged()
        => this.DefaultGlobalScaleChanged.InvokeSafely();

    /// <summary> Safely invoke <seealso cref="DefaultFontChanged"/>. </summary>
    internal void InvokeFontChanged()
        => this.DefaultFontChanged.InvokeSafely();

    /// <summary> Safely invoke <seealso cref="DefaultStyleChanged"/>. </summary>
    internal void InvokeStyleChanged()
        => this.DefaultStyleChanged.InvokeSafely();

    private static InterfaceManager WhenFontsReady()
    {
        var im = Service<InterfaceManager>.GetNullable();
        if (im?.dalamudAtlas is not { } atlas)
            throw new InvalidOperationException($"Tried to access fonts before {nameof(SetupHooks)} call.");

        if (!atlas.HasBuiltAtlas)
            atlas.BuildTask.GetAwaiter().GetResult();
        return im;
    }

    private static void CallOriginalKernelDeviceSwapChainPresent(PresentDelegate original, nint thisPtr)
        => CallTimedOriginalKernelDeviceSwapChainPresent(original, thisPtr, default);

    private static void CallTimedOriginalKernelDeviceSwapChainPresent(PresentDelegate original, nint thisPtr, FrameTimingProbe timing)
    {
        // A synchronous presentation callback must acquire its own nonblocking framework guard.
        // Restore the caller's exact recursion depth even when the native call throws.
        using var presentation = ThreadSafety.EnterNativePresentation(timing);
        using var continuation = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.KernelNativePresent));
        original(thisPtr);
        continuation.End();
    }

    private static void ResetWindowFocus()
    {
        WindowSystem.HasAnyWindowSystemFocus = false;
        WindowSystem.FocusedWindowSystemNamespace = string.Empty;
        WindowSystem.ShouldInhibitAtkCloseEvents = false;
        WindowSystem.ShouldInhibitAtkCollisions = false;
    }

    private void OnLogin()
    {
        var player = Service<Game.Player.PlayerState>.GetNullable();
        if (player == null)
            return;

        var contentId = player.ContentId;
        if (contentId == 0)
            return;

        var assignment = this.dalamudConfiguration.CharacterStyleAssignments
                             .FirstOrDefault(x => x.ContentId == contentId);
        if (assignment?.StyleName is not { Length: > 0 } styleName)
            return;

        var style = this.dalamudConfiguration.SavedStyles?.FirstOrDefault(x => x.Name == styleName);
        if (style == null)
        {
            Log.Warning("Character style assignment references unknown style {StyleName}, ignoring", styleName);
            return;
        }

        Log.Verbose("Applying character style assignment: {StyleName} for ContentId {ContentId}", styleName, contentId);
        style.Apply();
        this.dalamudConfiguration.ChosenStyle = styleName;
        this.InvokeStyleChanged();
        this.dalamudConfiguration.QueueSave();
    }

    private unsafe void FrameworkOnUpdate(IFramework framework1)
    {
        using var callback = this.callbackLifetime.Enter();
        if (!callback.CanUseBackend)
            return;

        // Delay hook installation until Framework is set up and has fired its first update.
        // Some graphics drivers seem to consider the game's shader cache as invalid if we hook too early.
        // The game loads shader packages on the file thread and then compiles them. It will show the logo once it is done.
        // This is a workaround, but it fixes an issue where the game would take a very long time to get to the title screen.
        // NetworkModuleProxy is set up after Lua scripts are loaded (EventFramework.LoadState >= 5), which can only happen
        // after the shaders are compiled (if necessary) and loaded. AgentLobby.Update doesn't do much until this condition is met.
        var current = CSFramework.Instance();
        if (current == null || current->GetNetworkModuleProxy() == null)
            return;

        try
        {
            using (this.hookCleanupLock.EnterScope())
            {
                using var chain = this.TryStartGameSetup();
                if (chain.IsEmpty())
                    return;

                this.framework.Update -= this.FrameworkOnUpdate;
                this.SetupHooks(Service<TargetSigScanner>.Get(), Service<FontAtlasFactory>.Get(), chain.Get());
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not set up interface hooks");

            try
            {
                Service<InterfaceManagerWithScene>.ProvideException(ex);
            }
            catch (InvalidOperationException) when (Service<InterfaceManagerWithScene>.GetAsync().IsCompleted)
            {
                // Shutdown already settled the scene.
            }
            finally
            {
                // An admitted callback may need the framework thread to finish its native call.
                _ = this.ClearHooksAfterSetupFailure();
            }
        }
    }

    /// <summary>Removes partially installed hooks before releasing the retained display target.</summary>
    /// <returns>A task that completes after cleanup has finished or its failure has been logged.</returns>
    private async Task ClearHooksAfterSetupFailure()
    {
        try
        {
            await this.ClearHooks().ConfigureAwait(false);
            // Serialize cache release with service disposal, which awaits the same hook cleanup task.
            using (this.hookCleanupLock.EnterScope())
                SwapChainHelper.ResetGameDisplaySwapChain();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not clear partially installed interface hooks");
        }
    }

    /// <summary>Stops interception and shares one task for draining callbacks and releasing hooks.</summary>
    /// <returns>The shared hook cleanup task.</returns>
    /// <remarks>Invoke on the framework thread while it is running.</remarks>
    private Task ClearHooks()
    {
        using (this.hookCleanupLock.EnterScope())
        {
            if (this.hookCleanupTask is not null)
                return this.hookCleanupTask;

            this.callbackLifetime.Stop();
            this.frameTimingOverlaySource = FrameTimingSource.None;
            this.framework.Update -= this.FrameworkOnUpdate;
            this.wndProcHookManager.PreWndProc -= this.WndProcHookManagerOnPreWndProc;
            this.framework.Update -= this.RefreshPresentationRoute;
            this.StopPresentationRoute();

            // Disable without freeing trampolines or clearing fields still used by admitted callbacks.
            this.kernelDeviceSwapchainPresentHook?.Disable();
            this.kernelSwapChainResizeHook?.Disable();
            this.setCursorHook?.Disable();

            return this.hookCleanupTask = Task.Run(this.FinishClearHooks);
        }
    }

    /// <summary>Drains complete callbacks before disposing hooks and outstanding resize scopes.</summary>
    private void FinishClearHooks()
    {
        // Hold no framework, device, render, or snapshot guard while native continuations finish.
        this.callbackLifetime.WaitForDrain();
        // An initialization callback admitted before Stop may have subscribed after the first removal.
        this.wndProcHookManager.PreWndProc -= this.WndProcHookManagerOnPreWndProc;
        Interlocked.Exchange(ref this.kernelDeviceSwapchainPresentHook, null)?.Dispose();
        Interlocked.Exchange(ref this.kernelSwapChainResizeHook, null)?.Dispose();
        Interlocked.Exchange(ref this.setCursorHook, null)?.Dispose();
        this.routeCleanup?.GetAwaiter().GetResult();
    }

    /// <summary>Releases fonts, the backend, and deferred resources after hook cleanup.</summary>
    private void DisposeInterfaceResources()
    {
        this.assertHandler.Dispose();

        // The retained font lock requires explicit release; disposing its handle or atlas does not release it.
        Interlocked.Exchange(ref this.defaultFontResourceLock, null)?.Dispose();

        // Release font handles before their owning atlas.
        this.DefaultFontHandle?.Dispose();
        this.DefaultFontHandle = null;

        this.MonoFontHandle?.Dispose();
        this.MonoFontHandle = null;

        this.IconFontHandle?.Dispose();
        this.IconFontHandle = null;

        this.IconFontFixedWidthHandle?.Dispose();
        this.IconFontFixedWidthHandle = null;

        Interlocked.Exchange(ref this.dalamudAtlas, null)?.Dispose();
        Interlocked.Exchange(ref this.backend, null)?.Dispose();
        using (this.hookCleanupLock.EnterScope())
            SwapChainHelper.ResetGameDisplaySwapChain();

        // Drain remaining retirement actions after backend disposal, without acquiring snapshot write access.
        foreach (var action in this.frameRetireActions)
            action.InvokeSafely();
        this.frameRetireActions.Clear();
        while (this.pendingRetireQueue.TryDequeue(out var action))
            action.InvokeSafely();
    }

    /// <summary>Gets or initializes the game swap-chain backend and checks font readiness.</summary>
    /// <param name="swapChain">The presentation target.</param>
    /// <param name="flags">Flags passed to <see cref="IDXGISwapChain.Present"/>.</param>
    /// <param name="target">Classification by exact interface identity.</param>
    /// <param name="route">Owner of the native callback, if any.</param>
    /// <returns>The initialized backend, if any, and the readiness outcome.</returns>
    /// <remarks>The caller must hold <see cref="ThreadSafety.NativeFrameworkRenderSyncRoot"/>
    /// and <see cref="renderDalamudLock"/>.</remarks>
    private unsafe (IImGuiBackend? Backend, FrameTimingOutcome Outcome) RenderDalamudCheckAndInitialize(
        IDXGISwapChain* swapChain, uint flags, ref FrameTimingTarget target, DisplayHooks? route)
    {
        // Status probes do not submit a frame.
        if ((flags & DXGI.DXGI_PRESENT_TEST) != 0)
            return (null, FrameTimingOutcome.Test);

        if (route != null ? !this.MatchesDisplayRoute(route, swapChain) : !SwapChainHelper.IsGameDeviceSwapChain(swapChain))
        {
            target = FrameTimingTarget.Other;
            return (null, FrameTimingOutcome.OtherTarget);
        }

        target = FrameTimingTarget.Display;

        Debug.Assert(this.dalamudAtlas is not null, "dalamudAtlas should have been set already");

        var activeBackend = this.backend;
        // A verified display callback can arrive before the first game Step. Only the
        // owner thread may construct the game backend, and this path cannot publish a draw.
        if (activeBackend == null && this.gameSetupStarted && ThreadSafety.IsMainThread &&
            Volatile.Read(ref this.gamePresentActive) == 0 && !this.isInitializingBackend)
        {
            var live = this.getGameTarget();
            if (live.Kernel != 0)
                activeBackend = this.AcquireGameBackend(live.Kernel, Volatile.Read(ref this.gameTargetGeneration));
        }

        if (activeBackend is null)
        {
            if (this.isInitializingBackend || this.gameSetupStarted)
                return (null, FrameTimingOutcome.BackendUnavailable);

            this.isInitializingBackend = true;
            try
            {
                activeBackend = this.InitBackend(swapChain);
            }
            finally
            {
                this.isInitializingBackend = false;
            }
        }

        // Keep startup work moving even when the atlas depends on work in these queues.
        // A consumed snapshot also appears empty. After the first publication the next
        // game draw owns both queues, except when draining work on a terminal device.
        if (activeBackend is Dx11Win32Backend { IsGameBackend: true, IsSnapshotLockHeld: false } game &&
            (this.publicationKernel == 0 || game.IsDeviceLost || game.IsTargetIncompatible) &&
            nativePresentDepth == 0 && Volatile.Read(ref this.gamePresentActive) == 0 && !game.HasGameSnapshot &&
            !this.servicingDisplayQueues)
        {
            this.servicingDisplayQueues = true;
            try
            {
                var generation = Volatile.Read(ref this.gameTargetGeneration);
                var kernel = this.getGameTarget().Kernel;
                this.ProcessGameQueue(this.runBeforeImGuiRender, game, kernel, generation);
                this.ProcessGameQueue(this.runAfterImGuiRender, game, kernel, generation);
            }
            finally
            {
                this.servicingDisplayQueues = false;
            }
        }

        return this.CheckAtlas(activeBackend);
    }

    private (IImGuiBackend? Backend, FrameTimingOutcome Outcome) CheckAtlas(IImGuiBackend activeBackend)
    {
        if (!activeBackend.IsDeviceLost && !activeBackend.IsTargetIncompatible && !this.dalamudAtlas!.HasBuiltAtlas)
        {
            if (this.dalamudAtlas.BuildTask.Exception != null)
            {
                Log.Error(this.dalamudAtlas.BuildTask.Exception, "Failed to initialize Dalamud base fonts");
                Util.Fatal("Failed to initialize Dalamud base fonts.\nPlease report this error.", "Dalamud");
            }

            return (null, FrameTimingOutcome.BackendUnavailable);
        }

        return (activeBackend, FrameTimingOutcome.Completed);
    }

    /// <summary>Serializes backend initialization and overlay rendering when framework admission succeeds.</summary>
    /// <param name="swapChain">The presentation target.</param>
    /// <param name="flags">Flags passed to <see cref="IDXGISwapChain.Present"/>.</param>
    private unsafe void RenderDalamudDraw(IDXGISwapChain* swapChain, uint flags)
    {
        var target = FrameTimingTarget.Unknown;
        this.RenderTimedDalamudDraw(swapChain, flags, default, ref target);
    }

    private unsafe FrameTimingOutcome RenderTimedDalamudDraw(
        IDXGISwapChain* swapChain, uint flags, FrameTimingProbe timing, ref FrameTimingTarget target, DisplayHooks? route = null)
    {
        // Delivery is distinct from successful framework admission. A missing display callback
        // invalidates the optional hook without charging an add-on strike.
        if (nativePresentDepth == 1 && Volatile.Read(ref this.gamePresentActive) == Environment.CurrentManagedThreadId &&
            (flags & DXGI.DXGI_PRESENT_TEST) == 0 && route != null && this.MatchesDisplayRoute(route, swapChain))
        {
            // A contended draw can still supply the native result for this game call.
            target = FrameTimingTarget.Display;
            if (this.pendingDisplayDraw)
                this.displayDelivered = true;
        }

        // Middleware may hold the device lock needed by Step; waiting here can deadlock.
        // Reject contention before backend initialization, counters, or queued work.
        var admission = timing.Begin(FrameTimingSpan.MainAdmission);
        ThreadSafety.FrameworkScope framework = default;
        try
        {
            using (var frameworkGuard = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainFrameworkGuard)))
            {
                framework = ThreadSafety.EnterFramework(tryOnly: true);
                frameworkGuard.End(framework.Acquired ? FrameTimingOutcome.Completed : FrameTimingOutcome.Contended);
            }

            if (!framework.Acquired)
            {
                admission.End(FrameTimingOutcome.Contended, target);
                admission = default;
                return FrameTimingOutcome.Contended;
            }

            using var renderGuard = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainRenderGuard));
            using var renderLock = new FrameTimingRenderLock(this.renderDalamudLock, ref this.renderDepth);
            renderGuard.End();

            var readiness = this.RenderDalamudCheckAndInitialize(swapChain, flags, ref target, route);
            admission.End(readiness.Outcome, target);
            admission = default;

            if (readiness.Backend is not { } activeBackend)
                return readiness.Outcome;

            if (activeBackend is Dx11Win32Backend { IsGameBackend: true } game)
                return this.DrawDisplayPublication(game, timing);

            this.CumulativePresentCalls++;
            timing.RecordPoint(FrameTimingSpan.MainReadyAttempt, FrameTimingTarget.Display);

            using (var before = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainPreQueue), target))
            {
                this.PreImGuiRender();
                before.End();
            }

            if (!activeBackend.IsDeviceLost)
            {
                this.UpdateGameViewportFlags();
            }

            var outcome = activeBackend.Render(timing);

            using (var after = new FrameTimingSpanScope(timing.Begin(FrameTimingSpan.MainPostQueue), target))
            {
                this.PostImGuiRender();
                after.End();
            }

            return outcome;
        }
        finally
        {
            admission.End(FrameTimingOutcome.Failed, target);
            framework.Dispose();
        }
    }

    private void WndProcHookManagerOnPreWndProc(WndProcEventArgs args)
    {
        using var callback = this.callbackLifetime.Enter();
        if (!callback.CanUseBackend)
            return;

        if (args.Message == WM.WM_SETTINGCHANGE)
        {
            if (this.dalamudConfiguration.WindowIsImmersive)
            {
                if (MemoryHelper.EqualsZeroTerminatedWideString("ImmersiveColorSet", args.LParam) ||
                    MemoryHelper.EqualsZeroTerminatedWideString("VisualStyleChanged", args.LParam))
                {
                    this.SetImmersiveModeFromSystemTheme();
                }
            }
        }

        var r = this.backend?.ProcessWndProcW(args.Hwnd, args.Message, args.WParam, args.LParam);
        if (r is not null)
            args.SuppressWithValue(r.Value);
    }

    private void PreImGuiRender()
    {
        while (this.runBeforeImGuiRender.TryDequeue(out var action))
            action.InvokeSafely();
    }

    private void PostImGuiRender()
    {
        while (this.runAfterImGuiRender.TryDequeue(out var action))
            action.InvokeSafely();
    }

    private void PostImGuiCopy()
    {
        // Step invokes this under snapshot write exclusion. Retire the prior generation, then promote currently
        // pending cleanup into the next retirement batch.
        if (this.frameRetireActions.Count > 0)
        {
            foreach (var action in this.frameRetireActions)
                action.InvokeSafely();
            this.frameRetireActions.Clear();
        }

        while (this.pendingRetireQueue.TryDequeue(out var action))
        {
            using var promotion = FrameTimingDetail.Begin(
                DetailPhase.RetirePromotion, DetailGroup.Retirement, link: action.Request, linkCapture: action.CaptureId);
            this.frameRetireActions.Add(action);
            promotion.End();
        }
    }

    private unsafe void SetupHooks(
        TargetSigScanner sigScanner,
        FontAtlasFactory fontAtlasFactory,
        IDXGISwapChain* chain)
    {
        var bindings = GamePresentationBindings.Resolve(sigScanner);
        this.dalamudAtlas = fontAtlasFactory
            .CreateFontAtlas(nameof(InterfaceManager), FontAtlasAutoRebuildMode.Disable);
        using (this.dalamudAtlas.SuppressAutoRebuild())
        {
            this.DefaultFontHandle = (FontHandle)this.dalamudAtlas.NewDelegateFontHandle(
                e => e.OnPreBuild(tk => tk.AddDalamudDefaultFont(-1)));
            this.IconFontHandle = (FontHandle)this.dalamudAtlas.NewDelegateFontHandle(
                e => e.OnPreBuild(
                    tk => tk.AddFontAwesomeIconFont(
                        new()
                        {
                            SizePx = Service<FontAtlasFactory>.Get().DefaultFontSpec.SizePx,
                            GlyphMinAdvanceX = DefaultFontSizePx,
                            GlyphMaxAdvanceX = DefaultFontSizePx,
                        })));
            this.IconFontFixedWidthHandle = (FontHandle)this.dalamudAtlas.NewDelegateFontHandle(
                e => e.OnPreBuild(tk => tk.AddDalamudAssetFont(
                    DalamudAsset.FontAwesomeFreeSolid,
                    new()
                    {
                        SizePx = Service<FontAtlasFactory>.Get().DefaultFontSpec.SizePx,
                        GlyphRanges = [0x20, 0x20, 0x00],
                    })));
            this.MonoFontHandle = (FontHandle)this.dalamudAtlas.NewDelegateFontHandle(
                e => e.OnPreBuild(
                    tk => tk.AddDalamudAssetFont(
                        DalamudAsset.InconsolataRegular,
                        new()
                        {
                            SizePx = Service<FontAtlasFactory>.Get().DefaultFontSpec.SizePx,
                        })));
            this.dalamudAtlas.BuildStepChange += e => e.OnPostBuild(
                tk =>
                {
                    // Fill missing glyphs in MonoFont from DefaultFont.
                    tk.CopyGlyphsAcrossFonts(
                        tk.GetFont(this.DefaultFontHandle),
                        tk.GetFont(this.MonoFontHandle),
                        missingOnly: true);

                    // Fill missing glyphs in IconFontFixedWidth with IconFont and fit ratio
                    tk.CopyGlyphsAcrossFonts(
                        tk.GetFont(this.IconFontHandle),
                        tk.GetFont(this.IconFontFixedWidthHandle),
                        missingOnly: true);
                    tk.FitRatio(tk.GetFont(this.IconFontFixedWidthHandle));
                });
            this.DefaultFontHandle.ImFontChanged += (_, font) =>
            {
                var fontLocked = font.NewRef();
                this.framework.RunOnFrameworkThread(
                    () =>
                    {
                        // Update the ImGui default font.
                        ImGui.GetIO().Handle->FontDefault = fontLocked.ImFont;

                        // Update the reference to the resources of the default font.
                        this.defaultFontResourceLock?.Dispose();
                        this.defaultFontResourceLock = fontLocked;

                        // Broadcast to auto-rebuilding instances.
                        this.AfterBuildFonts.InvokeSafely();
                    });
            };
        }

        // This will wait for scene on its own. We just wait for this.dalamudAtlas.BuildTask in this.InitScene.
        _ = this.dalamudAtlas.BuildFontsAsync();

        var swapChainDesc = default(DXGI_SWAP_CHAIN_DESC);
        if (chain->GetDesc(&swapChainDesc).SUCCEEDED)
            this.gameWindowHandle = swapChainDesc.OutputWindow;

        try
        {
            // Requires that game window to be there, which will be the case once game swap chain is initialized.
            if (Service<DalamudConfiguration>.Get().WindowIsImmersive)
                this.SetImmersiveModeFromSystemTheme();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not enable immersive mode");
        }

        this.setCursorHook = Hook<SetCursorDelegate>.FromImport(
            null,
            "user32.dll",
            "SetCursor",
            0,
            this.SetCursorDetour);
        this.setCursorFallback = this.setCursorHook.Original;

        this.kernelSwapChainResizeHook = Hook<GameResizeDelegate>.FromAddress(bindings.Resize, this.KernelSwapChainResizeDetour);
        this.kernelSwapChainResizeFallback = Marshal.GetDelegateForFunctionPointer<GameResizeDelegate>(bindings.Resize);
        this.kernelDeviceSwapchainPresentHook = Hook<PresentDelegate>.FromAddress(bindings.Present, this.KernelDeviceSwapChainPresentDetour);
        this.kernelDeviceSwapchainPresentFallback = Marshal.GetDelegateForFunctionPointer<PresentDelegate>(bindings.Present);

        this.setCursorHook.Enable();
        this.kernelSwapChainResizeHook.Enable();
        this.hasFullFramePresent = bindings.HasFullFramePresent;
        this.SetupPresentationRoute(chain);
        this.framework.Update += this.RefreshPresentationRoute;
        this.kernelDeviceSwapchainPresentHook.Enable();
    }

    private nint SetCursorDetour(nint hCursor)
    {
        using var callback = this.callbackLifetime.Enter();
        var original = callback.IsTracked ? this.setCursorHook!.Original : this.setCursorFallback!;

        if (callback.CanUseBackend && this.lastWantCapture && (!this.backend?.IsImGuiCursor(hCursor) ?? false) && this.OverrideGameCursor)
            return default;

        return original(hCursor);
    }

    private void OnNewInputFrame()
    {
        var io = ImGui.GetIO();
        var dalamudInterface = Service<DalamudInterface>.GetNullable();
        var gamepadState = Service<GamepadState>.GetNullable();
        var keyState = Service<KeyState>.GetNullable();

        if (dalamudInterface == null || gamepadState == null || keyState == null)
            return;

        // Prevent setting the footgun from ImGui Demo; the Space key isn't removing the flag at the moment.
        io.ConfigFlags &= ~ImGuiConfigFlags.NoMouse;

        // fix for keys in game getting stuck, if you were holding a game key (like run)
        // and then clicked on an imgui textbox - imgui would swallow the keyup event,
        // so the game would think the key remained pressed continuously until you left
        // imgui and pressed and released the key again
        if (io.WantTextInput)
        {
            keyState.ClearAll();
        }

        // TODO: mouse state?

        var gamepadEnabled = (io.BackendFlags & ImGuiBackendFlags.HasGamepad) > 0;

        // Plugins can enable/disable this in io state without us noticing or showing the notifier
        gamepadState.EnableGamepadNav = (io.ConfigFlags & ImGuiConfigFlags.NavEnableGamepad) > 0;

        // NOTE (Chiv) Activate ImGui navigation  via L1+L3 press
        // (mimicking how mouse navigation is activated via L1+R3 press in game).
        if (gamepadEnabled
            && gamepadState.Raw(GamepadButtons.L1) > 0
            && gamepadState.Pressed(GamepadButtons.L3) > 0)
        {
            gamepadState.EnableGamepadNav ^= true;
        }

        if (!gamepadState.EnableGamepadNav || !this.dalamudConfiguration.AutoExitGamepadNavigation)
        {
            this.gamepadAutoExit.Reset();
        }
        else if (this.gamepadAutoExit.ShouldExit())
        {
            gamepadState.EnableGamepadNav = false;
        }

        if (gamepadEnabled && (io.ConfigFlags & ImGuiConfigFlags.NavEnableGamepad) > 0)
        {
            var northButton = gamepadState.Raw(GamepadButtons.North) != 0;
            var eastButton = gamepadState.Raw(GamepadButtons.East) != 0;
            var southButton = gamepadState.Raw(GamepadButtons.South) != 0;
            var westButton = gamepadState.Raw(GamepadButtons.West) != 0;
            var dPadUp = gamepadState.Raw(GamepadButtons.DpadUp) != 0;
            var dPadRight = gamepadState.Raw(GamepadButtons.DpadRight) != 0;
            var dPadDown = gamepadState.Raw(GamepadButtons.DpadDown) != 0;
            var dPadLeft = gamepadState.Raw(GamepadButtons.DpadLeft) != 0;
            var leftStickUp = gamepadState.LeftStick.Y > 0 ? gamepadState.LeftStick.Y / 100f : 0;
            var leftStickRight = gamepadState.LeftStick.X > 0 ? gamepadState.LeftStick.X / 100f : 0;
            var leftStickDown = gamepadState.LeftStick.Y < 0 ? -gamepadState.LeftStick.Y / 100f : 0;
            var leftStickLeft = gamepadState.LeftStick.X < 0 ? -gamepadState.LeftStick.X / 100f : 0;
            var l1Button = gamepadState.Raw(GamepadButtons.L1) != 0;
            var l2Button = gamepadState.Raw(GamepadButtons.L2) != 0;
            var r1Button = gamepadState.Raw(GamepadButtons.R1) != 0;
            var r2Button = gamepadState.Raw(GamepadButtons.R2) != 0;

            io.AddKeyEvent(ImGuiKey.GamepadFaceUp, northButton);
            io.AddKeyEvent(ImGuiKey.GamepadFaceRight, eastButton);
            io.AddKeyEvent(ImGuiKey.GamepadFaceDown, southButton);
            io.AddKeyEvent(ImGuiKey.GamepadFaceLeft, westButton);

            io.AddKeyEvent(ImGuiKey.GamepadDpadUp, dPadUp);
            io.AddKeyEvent(ImGuiKey.GamepadDpadRight, dPadRight);
            io.AddKeyEvent(ImGuiKey.GamepadDpadDown, dPadDown);
            io.AddKeyEvent(ImGuiKey.GamepadDpadLeft, dPadLeft);

            io.AddKeyAnalogEvent(ImGuiKey.GamepadLStickUp, leftStickUp != 0, leftStickUp);
            io.AddKeyAnalogEvent(ImGuiKey.GamepadLStickRight, leftStickRight != 0, leftStickRight);
            io.AddKeyAnalogEvent(ImGuiKey.GamepadLStickDown, leftStickDown != 0, leftStickDown);
            io.AddKeyAnalogEvent(ImGuiKey.GamepadLStickLeft, leftStickLeft != 0, leftStickLeft);

            io.AddKeyEvent(ImGuiKey.GamepadL1, l1Button);
            io.AddKeyEvent(ImGuiKey.GamepadL2, l2Button);
            io.AddKeyEvent(ImGuiKey.GamepadR1, r1Button);
            io.AddKeyEvent(ImGuiKey.GamepadR2, r2Button);

            if (gamepadState.Pressed(GamepadButtons.R3) > 0)
            {
                var configuration = Service<DalamudConfiguration>.Get();
                dalamudInterface.TogglePluginInstallerWindowTo(configuration.PluginInstallerOpen);
            }
        }
    }

    private void OnRendererDeviceLost(int reason)
    {
        this.eventAdmission?.Invalidate();
        Log.Error("Suspending the Dalamud overlay for this session after D3D11 device loss (0x{Reason:X8}).", reason);
        if (!this.observedDisplayResult && this.backend is Dx11Win32Backend { IsGameBackend: true })
            Log.Information("No DXGI Present result was observed. Display status and resumption are unavailable.");

        this.ReleaseOverlayInput();
    }

    private void OnTargetIncompatible()
    {
        this.eventAdmission?.Invalidate();
        Log.Error("Suspending the Dalamud overlay after a change of rendering device.");
        this.ReleaseOverlayInput();
    }

    private void ReleaseOverlayInput()
    {
        this.lastWantCapture = false;
        ResetWindowFocus();
        Service<GamepadState>.GetNullable()?.EnableGamepadNav = false;
        this.DrawSuppressed?.Invoke();
    }

    private void Display()
    {
        if (this.framework.IsFrameworkUnloading)
            return;

        // this is more or less part of what reshade/etc do to avoid having to manually
        // set the cursor inside the ui
        // This will just tell ImGui to draw its own software cursor instead of using the hardware cursor
        // The scene internally will handle hiding and showing the hardware (game) cursor
        // If the player has the game software cursor enabled, we can't really do anything about that and
        // they will see both cursors.
        // Doing this here because it's somewhat application-specific behavior
        // ImGui.GetIO().MouseDrawCursor = ImGui.GetIO().WantCaptureMouse;
        this.LastImGuiIoPtr = ImGui.GetIO();
        this.lastWantCapture = this.LastImGuiIoPtr.WantCaptureMouse;

        ResetWindowFocus();

        if (this.IsDispatchingEvents)
        {
            try
            {
                this.Draw?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error when invoking global Draw");

                // We should always handle this in the callbacks.
                Util.Fatal("An internal error occurred while drawing the Dalamud UI and the game must close.\nPlease report this error.", "Dalamud");
            }

            Service<NotificationManager>.GetNullable()?.Draw();
        }
        else
        {
            this.DrawSuppressed?.Invoke();
        }
    }

    /// <summary>Cleanup and its submission identity, without holding the recording session alive.</summary>
    internal readonly record struct Retirement(Action Callback, long Request, long CaptureId)
    {
        /// <summary>Preserves the usual per-handler error boundary for multicast cleanup actions.</summary>
        public void InvokeSafely()
        {
            if (!FrameTimingDetail.Enabled(DetailGroup.Retirement))
            {
                this.Callback.InvokeSafely();
                return;
            }

            foreach (var action in Delegate.EnumerateInvocationList(this.Callback))
            {
                try
                {
                    using var call = FrameTimingDetail.Begin(
                        DetailPhase.RetireAction, DetailGroup.Retirement, link: this.Request, linkCapture: this.CaptureId);
                    action();
                    call.End();
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "Exception during raise of {handler}", action.Method);
                }
            }
        }
    }

    /// <summary>
    /// Represents an instance of InstanceManager with scene ready for use.
    /// </summary>
    [ServiceManager.ProvidedService]
    public class InterfaceManagerWithScene : IServiceType
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="InterfaceManagerWithScene"/> class.
        /// </summary>
        /// <param name="interfaceManager">An instance of <see cref="InterfaceManager"/>.</param>
        internal InterfaceManagerWithScene(InterfaceManager interfaceManager)
        {
            this.Manager = interfaceManager;
        }

        /// <summary>
        /// Gets the associated InterfaceManager.
        /// </summary>
        public InterfaceManager Manager { get; init; }
    }
}
