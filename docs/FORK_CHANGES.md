# Dalamud Plus fork changes

Changes to Dalamud Plus relative to the imported upstream Dalamud 15.0.5.0 baseline at `c8eef8d3a`.

Last reviewed on 2026-12-25 against `main` at **`3eb1d1be0b992cf2b4223d7482eb75cc6f796772`** (`3eb1d1be0`).

## Rendering and presentation

[Dx11Win32Backend](../Dalamud/Interface/ImGuiBackend/Dx11Win32Backend.cs) and [InterfaceManager](../Dalamud/Interface/Internal/InterfaceManager.cs) separate UI construction from presentation in every presentation mode:

- Game-thread `Step` processes input, builds plugin/Dalamud UI, completes ImGui platform-window updates, captures the main viewport, and renders/presents secondary viewports.
- The outer [game Present](../Dalamud/Interface/Internal/InterfaceManager.GamePresentation.cs) selects one drawing point before Step. Each publication allows at most one main draw into the game texture, either before native Present or in the selected synchronous callback on the same thread.
- All routes require [verified kernel Present and resize routines](../Dalamud/Interface/Internal/GamePresentationBindings.cs). Setup checks unique signatures and the inspected code for both. A mismatch faults setup and cleans up partial hooks. A later change to the full-frame Present path skips overlay work for that call.
- When an early display callback starts initialization on the owner thread, [scene publication](../Dalamud/Interface/Internal/InterfaceManager.Initialization.cs) rechecks the game chain, texture and generation.
- Successful, skipped, and failed Steps converge on one original kernel Present call.

New [DrawDataSnapshot](../Dalamud/Interface/ImGuiBackend/DrawDataSnapshot.cs) copies main-viewport draw commands, vertices, indices, and supporting headers into owned unmanaged buffers. Copied draw-list headers expose only the three copied vectors. Texture IDs and callback payloads are borrowed. Buffer/header growth preserves allocation ownership on failure. Replay is disabled before capture and published only after copying, callback processing, secondary submission, and `PostCopy` succeed.

Snapshot replay keeps custom draw callbacks inline by default on every route. Neither NvPresent detection nor automatic device protection selects callback capture.

For a Debug comparison on the same route, set `DALAMUD_FORCE_GAME_THREAD_CALLBACK_CAPTURE=1` before launch. [Dx11Renderer](../Dalamud/Interface/ImGuiBackend/Renderers/Dx11Renderer.Callbacks.cs) then runs eligible callbacks during Step and composites the captured pixels during the main draw. Live blur commands split the stream in order. Capture falls back to direct drawing if the frame needs more than four layers, layer preparation fails or geometry upload fails. Release ignores the variable. Renderer tests can select capture in either build.

Eligible secondary viewports draw and present once per Step on their game/window-owning thread, before the native presentation handoff. Repeated setup, draw or Present failures delay retries for the affected window by up to 16 frames. A successful Present or a new size request resets the delay. On single-monitor setups the viewport check skips the fullscreen query.

Renderer resource setup retries the first three failures on the next eligible Step. Further failures double the retry interval up to 16 Steps. Successful setup resets the interval. Resize and device loss checks run before the delay applies.

`RunBeforeImGuiRender` and `RunAfterImGuiRender` normally bracket the selected main draw after secondary presentation. `CumulativePresentCalls` counts eligible publications, even if the selected callback never arrives. Startup can service both queues while the font atlas is pending without counting a publication.

[Blur](../Dalamud/Interface/ImGuiBackend/Renderers/Dx11Renderer.BlurRegions.cs) clips the scene copy and each pass to the pixels needed for the mask, including neighboring samples. Unsupported or near-full regions keep the full copy and intermediate passes. The renderer can [reuse two sets of scratch textures](../Dalamud/Interface/ImGuiBackend/Renderers/Dx11Renderer.BlurScratch.cs) when they fit together in 64 MiB. An oversized set can run alone.

## Frame Timing Monitor

Open the [Frame Timing Monitor](../Dalamud/Interface/Internal/Windows/FrameTimingMonitorWindow.cs) with `/xlframetimes` or **Dalamud > Frame Timing Monitor** in the Debug menu. Collection defaults to off. **Enable monitoring** controls the current session, and **Enable on startup** applies on the next launch. Closing the window stops live analysis while recording continues.

- [Live history](../Dalamud/Utility/Timing/FrameTimingRecorder.cs) shows raw framework update and kernel Present intervals. Overlay intervals connect first matching deliveries on the active game, DXGI or ReShade route. A contended delivery counts, while observation, repeats and unrelated targets do not. Select a spike to inspect nearby work, phase durations and snapshot age. Callback cadence cannot tell you how many frames reached the display.
- [Route history](../Dalamud/Utility/Timing/FrameTimingRoutes.cs) tracks changes, fallback reasons and strikes. The monitor distinguishes deliveries, admitted draws, misses and contention. Contention before Step adds no delivery or strike.
- Manual and timed captures keep a separate, bounded history. Timed captures can automatically export a local `.frametime` file even if a callback stops returning. **Inspect** shows work still open at the cutoff separately from completed timings. **Compare** accepts a saved baseline and a saved or frozen run, even with monitoring off.
- Select **Contributor probes > Plugin Draw and Update** before recording to see time spent in individual plugin handlers. Other probes trace lock waits, queued work, renderer callbacks, and resource retirement by thread. **GPU timing** samples selected D3D11 commands and enables the CPU probes needed to interpret them. Both options add overhead.
- With **Plugin Draw and Update** enabled, open **Charts > Frozen capture · Slow callbacks** to see the [longest completed calls](../Dalamud/Utility/Timing/SlowCallbackTable.cs). It keeps up to 16 full plugin Draw dispatches, 16 individual Draw or Update handlers and 16 calls across UI opening and framework stages. Times include nested calls. The rankings survive detail rollover and stay out of `.frametime` files.
- **Copy slow callbacks** copies all retained rows as JSON, including plugin names and load IDs even when file sanitization is on. Copy the report before replacing the frozen capture or exiting the game. Review it before sharing.
- **Sanitize captures** applies to exports of the next capture, including automatic saves and retries. **Export sanitized copy** also works on a frozen run or a supported saved file. [Sanitized exports](../Dalamud/Utility/Timing/FrameTimingCaptureFile.Sanitization.cs) omit user notes and remap identifiers within each file. Review recorded plugin names, build identifiers, and timings in **Inspect** before sharing.

CPU collector 7 and GPU collector 8 preserve route changes and callback roles in standard and sanitized files. Sanitizing a supported older file keeps its original collector version. **Compare** keeps older raw callback intervals separate from matched deliveries and omits overlay deltas when attribution is uncertain.

## Synchronization and resize

[ThreadSafety](../Dalamud/Utility/ThreadSafety.cs) adds a framework/render guard and a native-presentation handoff:

- Presentation uses nonblocking framework admission and skips the transaction on contention.
- The interface render lock serializes backend initialization, readiness checks, queues, counters, and replay. A same-thread flag rejects recursive backend construction.
- Initialization subscribes to `PreWndProc` before publishing the backend. If scene publication fails, it removes the subscription, restores the previous viewport and disposes the unpublished backend.
- Graphics transactions enter the native `ID3D11Multithread` gate before backend rendering/snapshot locks. Step holds snapshot write exclusion; replay and viewport capture use read exclusion.
- Native framework update/finalize work uses the framework guard. Managed framework ticks execute before its acquisition.
- Original kernel Present temporarily releases every recursive level of framework ownership on the calling thread, then restores the exact depth, including exceptional paths.
- Terminal rendering failure closes the optional texture queue without waiting for another frame. The interface can still settle queued public callbacks.

The backend requests automatic D3D11 multithread protection wherever available on every route, including when Smooth Motion is off or NvPresent participation is unknown. The `ProtectAllRoutes` switch in [InterfaceManager.Routes.cs](../Dalamud/Interface/Internal/InterfaceManager.Routes.cs) controls this policy independently of explicit device locking and callback capture.

The backend logs the request and reads the effective state before and after initial device entry. A missing `ID3D11Multithread` produces a warning. When requested, each backend device lock reasserts `SetMultithreadProtected(TRUE)` after entry because middleware can restore temporary settings. Disposal and construction rollback disable protection only if a setter reported a disabled-to-enabled transition. This shared Boolean cannot identify other components that have since come to rely on protection.

In Debug, `DALAMUD_BYPASS_D3D11_MULTITHREAD_PROTECTION=1` skips all protection changes, including reassertion and disposal. Explicit locking remains in place. Release ignores this variable. Debug logs the number of protected observations per 1,024 game frames at Information level. The read occurs before Step, outside native Present, independently of the previous DXGI result. Discard windows that include runtime creation, teardown, resize or route changes. Identical observed states or an unavailable interface make a comparison inconclusive.

The [game replacement hook](../Dalamud/Interface/Internal/InterfaceManager.GamePresentation.cs) owns the resize notification and buffer validation. A [display hook](../Dalamud/Interface/Internal/InterfaceManager.AsHook.cs) handles a standalone `ResizeBuffers` on the selected interface and forwards calls nested inside game resize. `BeginResize()` revokes replay under short writer transactions. The native call runs outside the device and snapshot writer locks.

Step skips work if resize is active on entry. Resize overlapping an already-started Step completes ImGui platform bookkeeping, then skips capture, secondary submission, and retirement. Replay resumes after all resize scopes finish and a fresh Step succeeds.

[ReShade lifecycle callbacks](../Dalamud/Interface/Internal/InterfaceManager.AsReShadeAddon.cs) revoke pending event draws for the selected chain or runtime. They leave plugin notifications and resize scopes to the replacement hooks. A failed resize or color-space change can produce the same destroy/init pair. Only verified target replacement or runtime restart resets the two-strike limit.

The backend retains its device across compatible [game target replacements](../Dalamud/Interface/ImGuiBackend/Dx11Win32Backend.GameTarget.cs). Without a matching DXGI result it checks the retained device before the next Step, even when the texture is missing. Confirmed device loss or an incompatible replacement suspends the overlay for the session. Native calls continue and a later successful Present does not restart drawing.

## Resource lifetime and textures

`InterfaceManager.DeferUntilFrameRetired(Action)` replaces end-of-render cleanup with two retirement batches. At `PostCopy`, the previous batch executes and pending actions become the next batch. Resources borrowed by a snapshot survive until a later successful capture replaces that frame. Resize and skipped Steps preserve the batches. Terminal suspension can retire outstanding resources. Shutdown drains both batches after backend disposal.

The texture/font changes apply this timing throughout rendering:

- Deferred texture disposal and font-lock release follow snapshot retirement.
- [ImGuiHelpers](../Dalamud/Interface/Utility/ImGuiHelpers.cs) queues blur-payload return when recording commands, replacing return on first replay. `BlurCallbackDataPool` rents/returns pooled slots atomically.
- [DrawListTextureWrap](../Dalamud/Interface/Textures/TextureWraps/Internal/DrawListTextureWrap.cs), [ViewportTextureWrap](../Dalamud/Interface/Textures/TextureWraps/Internal/ViewportTextureWrap.cs), and debug-preview eviction retain exact replaced COM references in cleanup closures. Replacement allocation completes before old ownership transfers.
- Offscreen draw-list drawing holds the framework and device guards through state backup, clearing, drawing, alpha conversion and restoration. Both passes retain the same views across concurrent texture replacement. Repeating the same empty resize skips another view swap.
- Viewport capture reads the current game texture or resolves a secondary viewport's managed renderer handle under graphics and snapshot exclusion. Resize suspension retries capture, including one-shot requests. Once published, [automatic captures](../Dalamud/Interface/Textures/TextureWraps/Internal/ViewportTextureWrap.UpdateQueue.cs) share one framework wakeup per texture manager. Each copy keeps its selected render phase.
- Viewport texture tracking and successful publication run outside the backend graphics locks. Cancellation can settle the first capture request during a copy. The callback keeps the unpublished views alive until it leaves those locks.
- [TextureManager](../Dalamud/Interface/Textures/Internal/TextureManager.cs) runs `RunDuringPresent` inline only when the caller owns the interface render lock; other callers queue work.
- `ITextureProvider.CreateFromTexFile(TexFile)` directly converts/creates on the calling thread without loader throttling, replacing blocking on the asynchronous loader's result.
- The alpha-fill drawer owns a 1x1 immutable white texture/SRV instead of fetching the shared white asset while holding graphics locks.
- [Built-in PNG and raw assets](../Dalamud/Storage/Assets/DalamudAssetManager.cs) load independently of texture workers waiting on presentation. The asset manager starts loading `Empty4X4` when the texture service becomes available. Notifications skip pending fallback icons.
- [Shared texture](../Dalamud/Interface/Textures/Internal/SharedImmediateTextures/SharedImmediateTexture.cs) rentals can release a cancelled request's reference without waiting for another framework tick. Known owners skip the registration lock. Rendering lookups reuse a release delegate and still retire each acquired reference.
- The [texture tracker](../Dalamud/Interface/Textures/Internal/TextureManager.BlameTracker.cs) checks up to 256 tags per tick. It excludes released textures from totals and keeps previews and exports tied to the selected resource when rows move.

### Conversion, readback and export

[OptionalRenderQueue](../Dalamud/Interface/Internal/OptionalRenderQueue.cs) limits independent texture work to eight reservations and 128 MiB of estimated retained resources. Each phase sets eligibility before running public callbacks. Optional jobs run afterward, with up to four attempts, four operations, 64 MiB of work and two polls per phase. These limits leave the public callbacks unchanged.

- [Prepared conversions](../Dalamud/Interface/Textures/Internal/TextureManager.ConversionHandoff.cs) can transfer to the before-render queue so the loader worker can take another request. The loader retains the input through result creation. Live requests that cannot reserve capacity keep their existing path.
- [Single-image readbacks](../Dalamud/Interface/Textures/Internal/TextureManager.StagedReadback.cs) can copy once before drawing and poll the staging texture on later frames without waiting for the GPU. Inline reads and requests for all images still map immediately. The same applies to CPU-readable textures, unrelated devices and requests that exceed the budget.
- [Conversion and readback](../Dalamud/Interface/Textures/Internal/TextureManager.FromExistingTexture.cs) require single-sample textures. Conversion retains its own wrapper before queuing work and selects slice zero at mip zero even for array views or views starting at a later mip. Matching full-size RGBA8 UNORM copies with one mip and slice can use `CopyResource`. `MakeOpaque` normally sets alpha in the conversion draw. A separate alpha pass remains available if the shader cannot load.
- [File export](../Dalamud/Interface/Textures/Internal/TextureManager.Wic.cs) creates a new temporary file exclusively and requests a backup when replacing an existing image. If replacement fails after renaming the original, the exporter attempts to restore it. Active encoders retain their WIC factory reference through completion.

## Initialization and render-state fixes

Backend cleanup makes the owned ImGui context current for renderer and input teardown. Rollback restores the ImGui and ImPlot contexts that were current before construction. Cleanup releases the snapshot and device references even if ImGui cleanup fails. Repeated cleanup is safe even when construction failed before device acquisition.

Input initialization retains its viewport handler before registration so it can undo partial setup. Cleanup unregisters only a window class that the handler successfully registered. The scene faults on a repeated viewport window-class collision in the same target generation or a repeated configuration error.

After an interrupted UI build, the backend discards the frame and tries to finish ImGui and platform bookkeeping safely. It allows one retry after successful cleanup. Unsafe completion or a second consecutive failure suspends rendering while preserving the original kernel Present call.

Renderer state backup moves before render-target mutation, restoring caller state on empty and exceptional paths. [D3D11DeviceContextStateBackup](../Dalamud/Interface/ImGuiBackend/Helpers/D3D11/D3D11DeviceContextStateBackup.cs) fixes trailing UAV-slot trimming to decrement the upper bound and offsets the restored UAV pointer to its first restored slot.

Callback capture and overlay replay now restore the exact viewport and scissor rectangle bindings. The backup tracks the two counts independently, including empty bindings and all 16 slots. The shared state backup preserves constant-buffer ranges where supported, unordered access counters and predication. It restores output bindings before shader inputs. Nested offscreen draws restore the enclosing pass.

## Swap-chain discovery and ownership

[SwapChainInspection](../Dalamud/Interface/Internal/Unwrapper/SwapChainInspection.cs) retains the live game chain and requires a single module to own all three `IUnknown` methods. [NvPresentDetector](../Dalamud/Interface/Internal/Unwrapper/NvPresentDetector.cs) matches that module's filename against `NvPresent64.dll`. Inspection stops there before querying the wrapper or inspecting its display methods. This identifies participation and cannot establish the driver's Smooth Motion setting.

Verified ReShade proxies expose the underlying interface through `QueryInterface`. Traversal rejects cycles and stops after 64 steps. Only a verified ReShade proxy above a verified system terminal can use [display hooks](../Dalamud/Interface/Internal/InterfaceManager.DisplayHooks.cs). The active installation retains the game and display interfaces and checks their exact identities on admission. A shared window alone cannot select a secondary chain. Game and add-on routes install no display hooks.

| Result | Evidence |
| --- | --- |
| `Detected` | The IUnknown methods belong to NvPresent. |
| `NotDetected` | Discovery reached a verified system DXGI or D3D11 terminal without NvPresent. |
| `Unknown` | Inspection could not establish either result. |

### ReShade route selection

The [Experimental settings tab](../Dalamud/Interface/Internal/Windows/Settings/Tabs/SettingsTabExperimental.cs) shows **Active this session** separately from the preference for the next launch. Settings, logs and the Frame Timing Monitor use the same [route decision](../Dalamud/Interface/Internal/ReShadeHandling/ReShadeRoute.cs). The fork checks the graphics layer order before applying the existing ReShade modes. With ReShade above NvPresent, **Default** can draw at event 75 after normal effects without hooking NvPresent. With no verified ReShade proxy, Dalamud draws in the game before native Present. ReShade effects can include the UI on this path.

| Requested mode | ReShade above system DXGI | ReShade above NvPresent |
| --- | --- | --- |
| Default | System Present after ReShade | Event 75 after normal effects |
| Unwrap | System Present after ReShade | Game |
| Do not handle | Proxy DXGI Present | Game |
| Legacy OnPresent | Verified `on_present` with ByteCode, proxy DXGI Present with VTable | Game |
| ReShade Addon (present) | Event 74 before normal effects | Event 74 before normal effects |
| ReShade Addon (reshade_overlay) | Event 81 during GUI processing | Event 81 during GUI processing |

Event routes require a verified Full build, matching [startup registration](#asynchronous-shutdown-and-native-callbacks) and [observed delivery](../Dalamud/Interface/Internal/ReShadeHandling/ReShadeEventAdmission.cs) during a game-drawn frame. Overlay also requires a single-sample RGBA8 or BGRA8 UNORM target. A missed delivery, ambiguous repeat or contention can trigger a strike. Each eligible game call incurs at most one. The first strike requires fresh observation. Two strikes keep drawing in the game until verified texture replacement or a matching runtime restart.

A missed display callback disables that display route for the current chain. When the game chain changes, the framework drains the old route before inspecting its replacement. [Secondary viewport discovery](../Dalamud/Interface/ImGuiBackend/Helpers/ReShadePeeler.cs) looks up module owners by method address and retains them for that traversal.

## Asynchronous shutdown and native callbacks

[ServiceManager](../Dalamud/Service/ServiceManager.cs) introduces one shared asynchronous unload task for explicit unload and initialization-failure cleanup. New `IInternalAsyncDisposableService` supports awaitable global and scoped disposal. `Dalamud.Unload` awaits the shared task before signaling completion.

Global service disposal can yield the framework thread while the manager waits for each service to finish before unloading its dependencies. The existing lookup rules extend through asynchronous disposal. IoC registration ends before disposal starts, and `Service<T>` retains the instance until disposal finishes or the failure is logged.

[Texture shutdown](../Dalamud/Interface/Textures/Internal/TextureManager.cs) closes both render queues and cancels unclaimed requests without another framework tick or Present. The [loader](../Dalamud/Utility/DynamicPriorityQueueLoader.cs) waits for work transferred to the render queue and releases owned inputs even if another cleanup fails. Active callbacks retain their resources through completion. The texture manager waits for optional jobs and active graphics operations before releasing the drawing and imaging services.

New [InterfaceCallbackLifetime](../Dalamud/Interface/Internal/InterfaceCallbackLifetime.cs) tracks presentation, kernel Present, resize, ReShade events, the interface's main-window WndProc handler, cursor, and deferred setup. Native detour scopes cover original native continuations; event/setup scopes cover managed handlers. Stopping rejects new backend work while retaining hook resources for running callbacks. Late detours use saved native targets after hooks are disposed.

Interface teardown becomes asynchronous:

1. Stop admission, detach handlers, and disable interception on the framework thread, retaining hooks/trampolines for running callbacks.
2. Revoke event admission and detach the active display hooks. Drain native continuations and the selected route's callbacks off-thread, outside graphics and framework guards, before releasing the retained interfaces. If another owner replaces the vtable or a hook cannot detach safely, the forwarding path stays alive.
3. Return graphics and window teardown to the framework thread. Dispose font resources, the backend, its contexts and secondary windows, then drain retirement queues.

Scene-setup failure uses the same hook cleanup before releasing the chain, without synchronously waiting inside the failing setup callback.

[Boot](../Dalamud.Boot/reshade_startup.cpp) can register ReShade callbacks once at the rewritten game entrypoint, before graphics setup or CLR startup. It requires a unique verified Full image, an eligible selection and an initial thread accompanied only by recognized Windows loader workers. Wine, unknown thread layouts, extra application threads, a busy loader and late injection prevent registration. Only explicit Overlay subscribes to event 81.

[Managed code](../Dalamud/Interface/Internal/ReShadeHandling/ReShadeAddonInterface.Registration.cs) binds the callbacks only when the module, API and mode match the completed registration. Framework route setup can adopt a completed registration missed at managed startup. It never adds listeners to a live dispatcher. Without a match, add-on requests fall back to game drawing. Shutdown stops admission, drains the managed receiver and detaches it. The rooted native callbacks remain inert until a compatible receiver attaches. Partial registration stays inert for the rest of the process.

[ReShade discovery](../Dalamud/Interface/Internal/ReShadeHandling/ReShadeAddonInterface.Exports.cs) refreshes the process-module snapshot at each route setup. It retains the selected module while checking its identity and exports. Steady-state presentation callbacks reuse that evidence.

## Hook registration and diagnostics

[HookManager](../Dalamud/Hooking/Internal/HookManager.cs) rejects a second undisposed hook with the same callback invocation list at the same resolved target. Reloaded, SafetyHook, and function-pointer-variable backends perform the check under the registration lock before native allocation/mutation. Disabled hooks reserve registration until disposal; duplicate creation throws `InvalidOperationException`.

Managed callback identity uses method and receiver reference across delegate types. Native delegate comparison includes the native pointer, and invocation-list order/length matters. The duplicate check is specific to each resolved address. Temporary presentation targets reject all hook chaining and process-wide backups.

`HookInfo` retains the resolved target after disposal. Verbose address-description work is skipped when verbose logging is disabled. [HookWidget](../Dalamud/Interface/Internal/Windows/Data/Widgets/HookWidget.cs) captures a separate original continuation per diagnostic hook and disposes the previous manual hook before replacement.

## Addon lifecycle dispatch

[AddonLifecycle](../Dalamud/Game/Addon/Lifecycle/AddonLifecycle.cs) restores the prior `isInvokingListeners` value in `finally` around complete dispatch. Empty dispatch no longer leaves later mutations deferred, and nested dispatch no longer clears the outer guard.

## Native overlays

[NativeOverlay](../Dalamud/Game/NativeUi/NativeOverlay.cs) and [OverlayAddon](../Dalamud/Game/NativeUi/OverlayAddon.cs) track each native node across layers and plugin scopes so callbacks and unload can safely remove registrations.

- The service drops the unused `AtkUnitBase.FireCallback` hook and registers `NamePlate` listeners on the framework thread. After late injection, it checks that `NamePlate` is ready before opening overlays and listens for logout in case it misses finalization. The global service and plugin scopes return their framework cleanup tasks for asynchronous disposal.
- The service rejects duplicate registrations by object identity or native address across all layers and owners. Each addon assigns distinct IDs before attachment, including for queued nodes. Setup, update and teardown callbacks skip nodes that earlier callbacks removed.
- If explicit detachment throws, the error reaches the caller and the node stops receiving updates. Its owner can retry removal before freeing the node. A failed unload detach keeps the node alive for a retry at finalization. If that fails, the service releases the registration after native destruction.
- After late injection, the service watches an existing unready `NamePlate` until setup, replacement, logout or disposal. Overlay addons and nodes copy only the virtual slots declared by ClientStructs. Addons retain zeroed padding for the lifecycle wrapper.
- An overlay node that throws during updates continues to receive callbacks. Only the first failure is logged until the next successful update.
- Overlay windows skip position and scale saves. [Node cleanup](../Dalamud/NativeUi/BaseTypes/Node/NodeBase.Base.cs) releases timelines even when the game destroys a node and schedules cleanup of leaked nodes on the framework thread when available. [Timeline labels](../Dalamud/NativeUi/Timelines/TimelineLabelSet.cs) release their keyframes. [Texture path lookup](../Dalamud/NativeUi/Extensions/AtkUldPartExtensions.cs) checks the texture type before reading a resource handle.

## Plugin archive installation

[PluginManager](../Dalamud/Plugin/Internal/PluginManager.cs) hardens repository plugin installation and updates:

- The installer uses `Directory.CreateTempSubdirectory` for staging and rejects rooted entry names. Before writing an entry, the installer requires its canonical destination to be strictly inside the canonical staging root, using an ordinal comparison that includes the trailing directory separator.
- Empty root directory markers from standard and legacy Windows ZIP writers are ignored without writing.
- The staged manifest is validated and updated with local installation metadata before the destination version directory is recreated. Archive or manifest rejection leaves existing files in that directory untouched.
- If an update fails, the installer restores the previous registration and keeps the update available for retry. Before shutdown, it tries to reload the previous version only if it was running, an active profile still wants it and it remains eligible for automatic loading. Manual bulk updates report failed plugins and leave the update button available for retry.
- Overlapping requests for the same installation, repository, channel and version share a result. If another update targets a different release, the installer asks you to retry. Each destination directory has one writer. A `<version>.broken` marker excludes incomplete updates from startup. The installer holds the marker open so another client can distinguish a live update from an interrupted one. The installer checks assembly metadata without activating plugins that a profile disables or startup policy blocks. Failed fresh installs still use a plugin-wide `.broken` marker if cleanup fails.
- If an asynchronous plugin throws or cancels during activation, the loader awaits its disposal before recovery. A disposal failure is logged separately.
- The installer writes the changelog cache after staging cleanup. A cache failure logs a warning and leaves the installed plugin in place.
- Under the plugin list lock, the installer rejects changelog writes from replaced instances and clears stale notes when a version supplies none. A null cache entry now falls back to the local manifest.

## File dialogs, console and plugin installer

- [File dialogs](../Dalamud/Interface/ImGuiFileDialog/FileDialog.Scan.cs) share two background slots for directory scans, metadata and sorting. Cancelled scans keep their slot until blocked reads return. Only the current request updates the visible list. Failed navigation preserves the last accepted path and offers a retry.
- The [console](../Dalamud/Interface/Internal/Windows/ConsoleLogProcessor.cs) splits events and matches filters on one worker. Each batch handles up to 128 events, 256 new lines and 1,024 history rows. Filter changes keep the last complete view visible while matching catches up. A regex timeout suspends filtering while raw messages continue to arrive.
- The installer builds [plugin and update lookups](../Dalamud/Interface/Internal/Windows/PluginInstaller/PluginAssociationIndex.cs), [scores and orders searches](../Dalamud/Interface/Internal/Windows/PluginInstaller/PluginSearch.cs) and [filters changelogs](../Dalamud/Interface/Internal/Windows/PluginInstaller/ChangelogFilter.cs) on background workers. Each keeps only the newest pending request. The UI discards obsolete results, matches updates by installed instance and preserves changelog publication order.
- **Remove from all collections** runs [asynchronously](../Dalamud/Plugin/Internal/Profiles/ProfileManager.cs) after the installer releases its list lock. It preserves the selected plugin's load state in the default profile, removes matching entries from other profiles and applies once. Replacement or failure stops further edits. Completed changes remain in place.
- [PluginManager](../Dalamud/Plugin/Internal/PluginManager.cs) checks for a replacement repository list before and after notifying subscribers. If the list changes during a download or notification, callers wait for the new third-party repositories to load. The [installer](../Dalamud/Interface/Internal/Windows/PluginInstaller/PluginInstallerWindow.cs) releases its list lock before requesting a refresh after a testing opt-in change.

## Configuration and plugin storage

- [Window persistence](../Dalamud/Interface/Windowing/Persistence/WindowSystemPersistence.cs) skips a save when a window still uses its defaults and has no stored preset. Edits and removals still queue saves.
- [Configuration](../Dalamud/Configuration/Internal/DalamudConfiguration.cs) coalesces queued saves while a background write is active. Ordinary framework updates return without waiting. Requests made during a write or its notification remain pending. Forced saves and disposal wait for the writer.
- [Server Info Bar](../Dalamud/Interface/Internal/Windows/Settings/Tabs/SettingsTabDtr.cs) visibility previews stay out of background saves. The fork synchronizes [`UserHidden`](../Dalamud/Game/Gui/Dtr/DtrBarEntry.cs) writes with the preview so concurrent edits to different titles survive. Discarding a preview keeps choices made through plugin controls. Undoing a reorder keeps newly registered entries.
- [Plugin storage](../Dalamud/Storage/ReliableFileStoragePluginScoped.cs) runs value-returning byte and text reads, backup lookups and decoding on workers with four read slots shared across plugins. `Exists` and reader callback overloads remain synchronous. File replacement waits for active readers, and scope and storage shutdown drain accepted reads and writes.

## Plugin services and text

- Older [server info bar wrappers](../Dalamud/Game/Gui/Dtr/DtrBarEntry.cs) can still implement the original read-only visibility getter. Setting visibility on a read-only wrapper throws `NotSupportedException`.
- The [plugin loader](../Dalamud/Plugin/Internal/Loader/LegacyClientStructs.cs) redirects legacy `SoundManager` and `ThreadManager` critical section field references to [overlapping fields](../lib/Compatibility/CriticalSections.cs) when using the host ClientStructs. Only the in-memory copy changes. The [Excel build](../lib/Directory.Build.targets) adds [forwarding getters](../lib/Compatibility/ExperimentalSheets.cs) for the former experimental `FishParameter` and `MainCommand` names.
- [`DalamudPluginInterface.CreateAsync<T>`](../Dalamud/Plugin/DalamudPluginInterface.cs) can finish casting the result without returning to the caller's scheduler. This avoids a deadlock when `Create<T>` blocks the framework thread.
- [IPC call gates](../Dalamud/Plugin/Ipc/Internal/CallGateChannel.cs) cache signatures by weak delegate identity. Each call converts arguments and invokes the same captured target even if a plugin replaces the delegate during conversion.
- [`SeString.Parse(ReadOnlySpan<byte>)`](../Dalamud/Game/Text/SeStringHandling/SeString.cs) decodes plain text up to the first NUL from one owned byte copy. It preserves malformed UTF-8 bytes until an edit or forced encoding. Structured input and explicit pointer lengths keep the general decoder. `TextValue` reads a single text provider directly.
- The [SeString evaluator](../Dalamud/Game/Text/Evaluator/SeStringEvaluator.cs), payloads and UI use `ToString()` on Lumina strings and spans. The `ExtractText` extensions for [`CStringPointer`](../Dalamud/Utility/CStringExtensions.cs) and [`Utf8String`](../Dalamud/Utility/Utf8StringExtensions.cs) now call the span's `ToString()` internally.

## Developer plugin location settings

[DevPluginsSettingsEntry](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginsSettingsEntry.cs) replaces per-frame DLL/manifest filesystem checks with [DevPluginPathValidationCache](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginPathValidationCache.cs) and keeps editing state in [DevPluginLocationEditor](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginLocationEditor.cs):

- DLL and sibling `.json` existence checks run on background workers, with at most two running probes per cache. Drawing, validity checks, and Save consume cached state without waiting for filesystem I/O.
- Observations refresh after one second from worker completion while the widget is drawn; previous observations remain visible during refresh. Reset, removal, and resubmission reject late results. Running probes retain their slots until completion, including after invalidation.
- Draft text stays separate from accepted paths. Enter submits a replacement for a fresh check; success requires filesystem validation and a duplicate check against the current accepted locations. Rejection restores the accepted input and retains feedback.
- Editing again, cancelling, removing a row, or reloading settings prevents outstanding submissions from committing. Stable row identities and input revision IDs restore text retained by native ImGui after rejected or discarded edits.
- [SettingsWindow](../Dalamud/Interface/Internal/Windows/Settings/SettingsWindow.cs) advances pending submissions even when tabs, search, or disabled developer mode hide the field. Save remains blocked until submitted replacements resolve or are cancelled; ordinary filesystem warnings do not block it.
- Adding a duplicate location stops before the editor can change startup assertions or request the developer badge. A failed addition shows the error for five seconds without scheduling a delayed task.
- Switching tabs preserves accepted edits and pending path checks. The [Experimental tab](../Dalamud/Interface/Internal/Windows/Settings/Tabs/SettingsTabExperimental.cs) respects a startup ImGui assertion choice made during the current edit, even if the user adds another location before saving.

## Module-cache refactor

[CurrentProcessModules](../Dalamud/Support/CurrentProcessModules.cs) replaces its explicit static backing field with property backing storage and clarifies the cache/invalidation documentation.

## Native crash handler and tooling

- The crash handler's private [miniz header](../DalamudCrashHandler/miniz.h) disables unused stdio-based ZIP APIs with `MINIZ_NO_STDIO`.
- The standalone SRELL [sample](../lib/srell3_009/misc/sample01.cpp) and [Unicode generator](../lib/srell3_009/unicode/updataout.cpp) match diagnostic format specifiers to their argument types. These changes do not modify the regex engine used by Boot.

## Build and dependencies

| Change | Effect |
| --- | --- |
| `tools/find-cmake.cmd`: `vswhere -products *` | Includes standalone Visual Studio Build Tools in CMake discovery. |
| `sqlite-net-pcl`: **1.9.172 -> 1.11.285** | Updates the database dependency/native packaging graph to SQLitePCLRaw 3.0.3 and SourceGear.sqlite3 3.53.3. |
| Injector direct `System.Security.Cryptography.Pkcs` **8.0.2** | Overrides PeNet's transitive 8.0.1 dependency. |
| Standalone testbed direct `Newtonsoft.Json` **13.0.4** | Overrides the old 9.0.1 resolution through Veldrid in the project that disables central package management. |
| [Lumina.Excel.Generator](../lib/Directory.Build.targets) YamlDotNet **16.3.0 -> 18.1.2** | Applies the override only to this generator and only while it references 16.3.0. |

## Fork identity and documentation

- The README and Changelog window direct support requests to the **Dalamud Plus** issue tracker. About links to `ConfoundedHermit/DalamudPlus` and identifies the upstream source separately.
- CODEOWNERS changes from the upstream maintainer group to `@ConfoundedHermit`.
- The contribution policy accepts AI-assisted contributions with contributor responsibility, replacing upstream's prohibition.
- README removes the obsolete `Dalamud.Injector.Boot` entry and adds build/test, release ZIP/checksum, injection/directory-override, Wine, and launcher-reversion instructions.
- New bug/feature issue forms collect reproduction/use cases, fork tag/commit, launcher/host, GPU/driver, frame generation, ReShade/overlays, plugin details, and supporting logs.
- New [FORK-MAINTENANCE.md](FORK-MAINTENANCE.md) defines upstream mirror `master`, fork development/release `main`, upstream ingestion, automation settings, and release handling.

## CI and release automation

### Build CI

[Build CI](../.github/workflows/main.yml) uses explicit read-only repository permissions and removes upstream certificate signing, attestation, and distribution-repository deployment. The Windows build stops if `Dalamud.csproj` fails so a successful injector build cannot mask the failure. Checkout steps across workflows are pinned to checkout v4.3.1 by SHA.

Debug and Release jobs record the selected .NET environment and run VSTest crash-blame diagnostics with mini dumps, normal console logging, and TRX results under `TestResults`. ProcDump setup is best-effort, with standard blame diagnostics retained if setup fails. Failed jobs upload per-configuration results and matching `cimgui`, `cimplot`, and `cimguizmo` DLLs/PDBs as diagnostic artifacts retained for seven days.

### Release tags and packaging

[tools/release.ps1](../tools/release.ps1) creates one local annotated date tag on clean `main`, replacing automatic version edits, commits, and pushing. Tags use `dalamud-plus/vYYYYMMDD` with an optional positive same-day sequence. The helper checks calendar dates and existing tag names and reads `DalamudVersion` from `Dalamud/Dalamud.csproj` for the annotation.

New [release.yml](../.github/workflows/release.yml) handles published fork releases. It checks tag/checkout identity and fork/main history, builds/tests Release, creates the hash manifest, checks required bundle files, and packages `bin/Release` contents at the ZIP root. It uploads `Dalamud-win-x64.zip` and its SHA-256 companion using job-scoped write permission. Reruns can replace matching assets with `--clobber`.

### Changelogs

[Changelog generation](../.github/generate_changelog.py) changes from latest-numeric-tag/associated-PR queries and Discord posting to offline Git generation for an explicit fork tag. It accepts an ancestral previous tag or selects the nearest reachable earlier fork release. Direct and merge commits include authors and commit/compare links, with escaped subjects/authors.

The [changelog workflow](../.github/workflows/generate-changelog.yml) restricts tag pushes to `dalamud-plus/v*` and requires an explicit release tag for manual runs from `main`. On release publication, a separate job with write permission replaces only the generated section and preserves handwritten notes. The workflow drops the `requests` dependency and Discord webhook.

### Upstream integration

New [upstream-sync.yml](../.github/workflows/upstream-sync.yml) and [sync_upstream.py](../.github/sync_upstream.py) maintain the clean upstream mirror and open integration PRs into `main`. They fetch tips without tags, stop on mirror divergence or merge conflicts, prepare a merge on a detached checkout, and publish the mirror/candidate branch through a non-forcing atomic push. Candidate branches identify the source revision pair, and existing closed PRs for that pair are respected.

The [maintenance guide](FORK-MAINTENANCE.md#ingest-upstream-changes) directs manual conflict resolution to a separate integration branch and draft PR. Landing it with a merge commit preserves the imported upstream history.

### Dependency updates and backups

[Submodule automation](../tools/update-fork-submodule.py) prepares ClientStructs and Lumina.Excel updates in detached worktrees. It opens PRs from immutable branches targeting `main` in place of forced updates to branches targeting `master`. Scheduled runs require `ENABLE_SUBMODULE_UPDATES=true`.

[Backup automation](../tools/mirror-fork.py) replaces daily forced pushes with optional backups to fork-owned GitLab and Codeberg mirrors every six hours. Pushes are atomic per destination, without forcing or deleting refs. Scheduled runs require `ENABLE_MIRROR_BACKUP=true` and configured destinations/keys.

The new upstream sync runs every six hours or on manual dispatch. `tag-build.yml` and `rollup.yml` are removed from `main`, retiring automatic numeric tagging and the upstream `api16` rollup.

## Regression-test additions

New fixtures cover snapshot allocation and resize, backend construction and admission, draw-list and texture dispatch synchronization, secondary viewports, native presentation lock handoff, asynchronous shutdown, duplicate hooks and add-on dispatch.

[Native overlay tests](../Dalamud.Test/Game/NativeUi/OverlayAddonTests.cs) use stack-allocated nodes to check distinct IDs, removal during callbacks, owner isolation, reattachment and detach retries. They also distinguish resource and kernel textures. The [self-test window](../Dalamud/Interface/Internal/Windows/SelfTest/SelfTestWindow.cs) cleans up the current step before skipping it.

[Swap-chain tests](../Dalamud.Test/Interface/SwapChainInspectionTests.cs) check exact NvPresent ownership, conflicting method owners, misleading filenames, bounded ReShade traversal and cycles. [Initialization tests](../Dalamud.Test/Interface/BackendInitializationAdmissionTests.cs) exercise failures and retries against a controlled game target. [Shutdown tests](../Dalamud.Test/Interface/InterfaceShutdownTests.cs) dispatch registered chain and runtime callbacks, check revocation without a second resize notification and verify that cleanup drains the old receiver before another can attach.

[Presentation tests](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.cs) cover one-shot callbacks over changing back buffers, blur regions, live blur between layers, direct replay fallback, and independent viewport and scissor restoration. [Renderer tests](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.RendererDetails.cs) exercise the layer limit and delayed retry after allocation failure. Additional fixtures cover [game target replacement](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.GameTarget.cs), [interrupted frames](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.InterruptedFrame.cs), [blur scratch reuse](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.BlurScratch.cs) and [graphics state](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.GraphicsState.cs).

[Texture dispatch](../Dalamud.Test/Interface/TexturePresentationDispatchTests.cs), [readback](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.Readback.cs), [automatic updates](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.AutomaticUpdates.cs) and [shutdown](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.TextureShutdown.cs) fixtures check phase limits, busy staging maps, cancellation, ownership and completion without another frame.

Frame timing fixtures cover [session and history bounds](../Dalamud.Test/Utility/FrameTimingRecorderTests.cs), [capture deadlines](../Dalamud.Test/Utility/FrameTimingCaptureDeadlineTests.cs), [automatic export](../Dalamud.Test/Utility/FrameTimingAutomaticExportTests.cs), [plugin attribution](../Dalamud.Test/Game/FrameTimingPluginTests.cs), [GPU query lifetime](../Dalamud.Test/Utility/FrameTimingGpuPoolTests.cs), [saved comparisons](../Dalamud.Test/Interface/FrameTimingMonitorComparisonTests.cs), and [sanitized files](../Dalamud.Test/Utility/FrameTimingSanitizedFileTests.cs). [Route tests](../Dalamud.Test/Utility/FrameTimingRouteRangeTests.cs) check delivery and attribution across route changes. [Contributor](../Dalamud.Test/Utility/FrameTimingCaptureTests.Contributors.cs) and [monitor](../Dalamud.Test/Interface/FrameTimingMonitorWindowTests.cs) fixtures cover ranking limits, detail rollover, clipboard output and exclusion from saved files.

The blocking simulated ReShade dispatcher uses a dedicated long-running task instead of `Task.Run`, preventing ThreadPool contention from delaying its paused callback.

New `DevPluginPathValidationCacheTests`, `DevPluginLocationEditorTests`, and `DevPluginPathInputTests` cover bounded/background checks, stale observations, invalidation and queue order, submitted-edit acceptance/rejection, cancellation and duplicates, hidden fields, and native ImGui input restoration.

Cache test coordination uses dedicated driver threads, and editor/shutdown coordinators await progress signals so shared ThreadPool probes and unload work can run on constrained runners. [Dalamud.Test.csproj](../Dalamud.Test/Dalamud.Test.csproj) always refreshes `Dalamud.Boot.dll` and the three native ImGui binding DLLs from the current configuration's build outputs.

New [archive extraction](../Dalamud.Test/Plugin/PluginArchiveExtractionTests.cs), [path validation](../Dalamud.Test/Plugin/PluginArchivePathValidationTests.cs), and [install failure](../Dalamud.Test/Plugin/PluginArchiveInstallFailureTests.cs) fixtures cover ZIP layout compatibility, containment checks, preservation of an existing version on manifest rejection, and cleanup after a load exception.

[Changelog tests](../Dalamud.Test/Plugin/InstalledPluginChangelogTests.cs) cover replacement, stale writes, blank notes and manifest fallback. [Repository tests](../Dalamud.Test/Plugin/PluginRepositoryRefreshTests.cs) change a URL during a download and check that existing callers wait for the new list. [Settings tests](../Dalamud.Test/Interface/SettingsIntegrationTests.cs) exercise concurrent visibility changes, preview save and discard, and startup assertion preferences.

File dialog, console, plugin installer and profile removal tests exercise blocked workers, stale results, progress during edits and partial failure. [Configuration](../Dalamud.Test/Configuration/DalamudConfigurationTests.cs) and [scoped storage](../Dalamud.Test/Storage/ReliableFileStorageTests.Scoped.cs) tests cover queued writes, competing reads and unload. Plugin creation, IPC and SeString fixtures check scheduler behavior, delegate replacement and malformed input.

The shutdown and automatic export tests let the coordinator release blocked work and use cancellation to bound the wait. [IPC unload tests](../Dalamud.Test/Plugin/CallGateChannelTests.cs) allow time between collection attempts while the channel remains alive. [Storage tests](../Dalamud.Test/Storage/ReliableFileStorageTests.cs) run their concurrent workload separately from other test collections.
