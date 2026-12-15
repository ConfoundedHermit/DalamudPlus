# Dalamud Plus fork changes

Changes to Dalamud Plus relative to the imported upstream Dalamud 15.0.4.3 baseline at `ccac3bfac`.

Last reviewed against `main` at **`db256cf5c368f0181f38417c9329c68a67cafafe`** (`db256cf5c`) on 2026-12-15.

## Rendering and presentation

[Dx11Win32Backend](../Dalamud/Interface/ImGuiBackend/Dx11Win32Backend.cs) and [InterfaceManager](../Dalamud/Interface/Internal/InterfaceManager.cs) separate UI construction from presentation in every presentation mode:

- Game-thread `Step` processes input, builds plugin/Dalamud UI, completes ImGui platform-window updates, captures the main viewport, and renders/presents secondary viewports.
- Presentation callbacks call `Render` to replay the main viewport snapshot, including repeated calls and calls from worker threads.
- The game kernel `SwapChain::Present` hook is required for scene setup in default DXGI, legacy ReShade, addon Present, and addon overlay modes. Missing the signature faults setup and cleans up partial hooks.
- Successful, skipped, and failed Steps converge on one original kernel Present call.

New [DrawDataSnapshot](../Dalamud/Interface/ImGuiBackend/DrawDataSnapshot.cs) copies main-viewport draw commands, vertices, indices, and supporting headers into owned unmanaged buffers. Copied draw-list headers expose only the three copied vectors. Texture IDs and callback payloads are borrowed. Buffer/header growth preserves allocation ownership on failure. Replay is disabled before capture and published only after copying, callback processing, secondary submission, and `PostCopy` succeed.

When the backend recognizes NvPresent, [Dx11Renderer](../Dalamud/Interface/ImGuiBackend/Renderers/Dx11Renderer.Callbacks.cs) captures custom draw callbacks from the main snapshot once per game frame during Step. Repeated presentations blend the captured pixels over each new scene. This keeps overlays visible when a plugin consumes its drawing data on the first call.

Blur commands split the draw stream so each blur samples the current scene in order. The renderer captures up to four full-resolution layers containing custom callbacks. It uses direct replay if NvPresent is absent, the frame needs more than four layers, or the renderer cannot prepare the layers or allocate geometry buffers. Direct replay can invoke callbacks repeatedly on presentation workers.

Eligible secondary viewports draw and present once per Step on their game/window-owning thread. Worker replay only submits the main snapshot, avoiding secondary Present calls that can block on window messages while the game thread waits in native Present.

`RunBeforeImGuiRender` and `RunAfterImGuiRender` now bracket main snapshot replay on the presentation thread, after secondary presentation. `CumulativePresentCalls` counts admitted attempts after readiness checks and before queued work.

## Frame Timing Monitor

Open the [Frame Timing Monitor](../Dalamud/Interface/Internal/Windows/FrameTimingMonitorWindow.cs) with `/xlframetimes` or **Dalamud > Frame Timing Monitor** in the Debug menu. Collection defaults to off. **Enable monitoring** controls the current session, and **Enable on startup** applies on the next launch. Closing the window stops live analysis while recording continues.

- [Live history](../Dalamud/Utility/Timing/FrameTimingRecorder.cs) tracks intervals between framework updates, kernel Present calls, and DXGI or ReShade callbacks. Select a spike to inspect nearby work, time spent in each phase, and the age of the main UI snapshot at replay. Callback intervals cannot tell you how many frames reached the display.
- Manual and timed captures keep a separate, bounded history. Timed captures can automatically export a local `.frametime` file even if a callback stops returning. **Inspect** shows work still open at the cutoff separately from completed timings. **Compare** accepts a saved baseline and a saved or frozen run, even with monitoring off.
- Select **Contributor probes > Plugin Draw and Update** before recording to see time spent in individual plugin handlers. Other probes trace lock waits, queued work, renderer callbacks, and snapshot reuse by thread. **GPU timing** samples selected D3D11 commands and enables the CPU probes needed to interpret them. Both options add overhead.
- **Sanitize captures** applies to exports of the next capture, including automatic saves and retries. **Export sanitized copy** also works on a frozen run or a supported saved file. [Sanitized exports](../Dalamud/Utility/Timing/FrameTimingCaptureFile.Sanitization.cs) omit user notes and remap identifiers within each file. Review recorded plugin names, build identifiers, and timings in **Inspect** before sharing.

## Synchronization and resize

[ThreadSafety](../Dalamud/Utility/ThreadSafety.cs) adds a framework/render guard and a native-presentation handoff:

- Presentation uses nonblocking framework admission and skips the transaction on contention.
- The interface render lock serializes backend initialization, readiness checks, queues, counters, and replay. A same-thread flag rejects recursive backend construction.
- Backend configuration and callbacks are installed before publishing the backend and scene service.
- Graphics transactions enter the native `ID3D11Multithread` gate before backend rendering/snapshot locks. Step holds snapshot write exclusion; replay and viewport capture use read exclusion.
- Native framework update/finalize work uses the framework guard. Managed framework ticks execute before its acquisition.
- Original kernel Present temporarily releases every recursive level of framework ownership on the calling thread, then restores the exact depth, including exceptional paths.
- Test presents, unrelated output windows, unavailable backends, and unbuilt font atlases leave presentation queues and bookkeeping untouched.

Recognized NvPresent participation enables automatic `SetMultithreadProtected(true)` in every presentation mode. The backend reasserts protection after native device entry and disables it during disposal only if it observed a disabled-to-enabled transition. A false policy makes no protection-setting calls; explicit device-gate use is independent of that policy.

`BeginResize()` introduces independent, idempotent scopes that can finish on another thread. Pending/active scopes revoke replay and advance a generation under short writer transactions. Native `ResizeBuffers` calls and ReShade destroy/init gaps execute without retaining a thread-owned device or snapshot writer lock.

Step skips work if resize is active on entry. Resize overlapping an already-started Step completes ImGui platform bookkeeping, then skips capture, secondary submission, and retirement. Replay resumes after all resize scopes finish and a fresh Step succeeds.

[ReShade lifecycle handling](../Dalamud/Interface/Internal/InterfaceManager.AsReShadeAddon.cs) retains each destroy callback's exact backend and resize scope, keyed by API-object identity. It separates nested destroy/init scopes from failed-init recovery, preserves outer pending scopes during recovery, ignores unrelated targets, and keeps unsuccessful targets suspended until recovery or cleanup.

## Resource lifetime and textures

`InterfaceManager.DeferUntilFrameRetired(Action)` replaces end-of-render cleanup with two retirement batches. At `PostCopy`, the previous batch executes and pending actions become the next batch. Resources borrowed by a snapshot survive until a later successful capture replaces that frame. Resize, skipped Steps, and failures before `PostCopy` preserve the batches; shutdown drains both after backend disposal.

The texture/font changes apply this timing throughout rendering:

- Deferred texture disposal and font-lock release follow snapshot retirement.
- [ImGuiHelpers](../Dalamud/Interface/Utility/ImGuiHelpers.cs) queues blur-payload return when recording commands, replacing return on first replay. `BlurCallbackDataPool` rents/returns pooled slots atomically.
- [DrawListTextureWrap](../Dalamud/Interface/Textures/TextureWraps/Internal/DrawListTextureWrap.cs), [ViewportTextureWrap](../Dalamud/Interface/Textures/TextureWraps/Internal/ViewportTextureWrap.cs), and debug-preview eviction retain exact replaced COM references in cleanup closures. Replacement allocation completes before old ownership transfers.
- Offscreen draw-list drawing holds the framework guard across state capture, clearing, rendering, alpha conversion, and restoration, including empty-data paths.
- Viewport capture reads the effective main display chain or resolves a secondary viewport's managed renderer handle under graphics/snapshot exclusion, replacing the assumed raw renderer-user-data layout. Resize suspension retries capture, including one-shot requests.
- Texture tracking and capture task completion execute outside backend graphics locks.
- [TextureManager](../Dalamud/Interface/Textures/Internal/TextureManager.cs) runs `RunDuringPresent` inline only when the caller owns the interface render lock; other callers queue work.
- `ITextureProvider.CreateFromTexFile(TexFile)` directly converts/creates on the calling thread without loader throttling, replacing blocking on the asynchronous loader's result.
- The alpha-fill drawer owns a 1x1 immutable white texture/SRV instead of fetching the shared white asset while holding graphics locks.

## Initialization and render-state fixes

Backend construction owns rollback for ImGui/ImPlot contexts, device references, renderer, input, and viewports. Renderer/input cleanup runs while the owned ImGui context is alive/current, followed by context, snapshot, and COM cleanup. Failure restores prior contexts, and repeated backend cleanup is guarded even after early device-acquisition failure.

Input initialization retains its viewport handler before failure can occur. Cleanup destroys windows before detaching callbacks and unregisters only a class it successfully registered. Renderer/input constructors release partial state before propagating failure.

Renderer state backup moves before render-target mutation, restoring caller state on empty and exceptional paths. [D3D11DeviceContextStateBackup](../Dalamud/Interface/ImGuiBackend/Helpers/D3D11/D3D11DeviceContextStateBackup.cs) fixes trailing UAV-slot trimming to decrement the upper bound and offsets the restored UAV pointer to its first restored slot.

Callback capture and overlay replay now restore the exact viewport and scissor rectangle bindings. The backup tracks the two counts independently, including empty bindings and all 16 slots.

## Swap-chain discovery and ownership

The ReShade-only internal unwrapper is replaced by [separate COM, ReShade, and NvPresent helpers](../Dalamud/Interface/Internal/Unwrapper/). Selected paths repeatedly peel ReShade/NvPresent in either nesting order, sharing cycle detection and a limit of 64 recognized wrappers.

COM checks cover mapped ranges, vtables/function pointers, exact `S_OK` with non-null query results, self-reference, and forward progress. Memory traversal uses actual region ends. The backend's separate ReShade/GShade peeler receives matching bounds and progress fixes.

`SwapChainForwardingResolver` derives NvPresent's wrapped chain from its `GetDesc` forwarding code. The decoder requires receiver/descriptor forwarding to vtable slot 12 and limits analysis to 128 bytes, 64 instructions, four aligned pointer fields, and field displacement `0x10000`. Unsupported instructions, control flow, argument clobbering, or forwarding layouts fail the selected strict unwrap path.

`NvPresentDetector.Inspect()` examines an owned local reference before hook-mode selection and global unwrapping:

| Result | Behavior |
| --- | --- |
| `Detected` | NvPresent module ownership enables device protection and main-viewport callback capture in every presentation mode. |
| `NotDetected` | Discovery reaches a system-directory DXGI/D3D11 terminal without NvPresent. |
| `Unknown` | Opaque, invalid, cyclic, or unresolved discovery logs a warning and retains the conditional fallback. |

Detection is independent of private forwarding decoding. Successful addon/legacy ReShade selection bypasses strict NvPresent unwrapping while using detection for protection policy.

[SwapChainHelper](../Dalamud/Interface/Internal/SwapChainHelper.cs) retains the acquired unwrapped COM reference until hooks/backend resources are disposed, replacing a cache whose pointer could outlive its temporary owner. Reset explicitly releases that reference.

## Asynchronous shutdown and native callbacks

[ServiceManager](../Dalamud/Service/ServiceManager.cs) introduces one shared asynchronous unload task for explicit unload and initialization-failure cleanup. New `IInternalAsyncDisposableService` supports awaitable global and scoped disposal, and `Dalamud.Unload` signals completion after the sequence finishes.

Each global unset starts on the framework thread while available and not unloading, then can yield that thread while disposal completes. IoC registration is removed before disposal; service-locator access lasts until completion or failure logging.

New [InterfaceCallbackLifetime](../Dalamud/Interface/Internal/InterfaceCallbackLifetime.cs) tracks presentation, kernel Present, resize, ReShade events, the interface's main-window WndProc handler, cursor, and deferred setup. Native detour scopes cover original native continuations; event/setup scopes cover managed handlers. Stopping rejects new backend work while retaining hook resources for running callbacks. Late detours use saved native targets after hooks are disposed.

Interface teardown becomes asynchronous:

1. Stop admission, detach handlers, and disable interception on the framework thread, retaining hooks/trampolines for running callbacks.
2. Await callback/native continuation completion off-thread without graphics/framework guards, then dispose hooks and the ReShade receiver and release resize scopes.
3. Return graphics/window teardown to the framework thread; dispose font resources, backend/contexts and secondary windows, release display-chain ownership, and drain retirement queues.

Scene-setup failure uses the same hook cleanup before releasing the chain, without synchronously waiting inside the failing setup callback.

ReShade addon disposal replaces native callback unregistration with atomic managed-receiver detachment. One rooted process-lifetime registration keeps native callbacks valid and inert after detachment. Successful registration can accept a replacement receiver; repeat disposal of an old receiver cannot detach its replacement. Partial registration remains rooted and unavailable for retry. Temporary import-hook callbacks and original delegates are retained for callers that already fetched a detour.

ReShade export discovery is deferred and uses the process-module cache instead of running in the outer class's static initializer.

## Hook registration and diagnostics

[HookManager](../Dalamud/Hooking/Internal/HookManager.cs) rejects a second undisposed hook with the same callback invocation list at the same resolved target. Reloaded, SafetyHook, and function-pointer-variable backends perform the check under the registration lock before native allocation/mutation. Disabled hooks reserve registration until disposal; duplicate creation throws `InvalidOperationException`.

Managed callback identity uses method and receiver reference across delegate types. Native delegate comparison includes the native pointer, and invocation-list order/length matters. Different callbacks can chain, and one callback can target different addresses.

`HookInfo` retains the resolved target after disposal. Verbose address-description work is skipped when verbose logging is disabled. [HookWidget](../Dalamud/Interface/Internal/Windows/Data/Widgets/HookWidget.cs) captures a separate original continuation per diagnostic hook and disposes the previous manual hook before replacement.

## Addon lifecycle dispatch

[AddonLifecycle](../Dalamud/Game/Addon/Lifecycle/AddonLifecycle.cs) restores the prior `isInvokingListeners` value in `finally` around complete dispatch. Empty dispatch no longer leaves later mutations deferred, and nested dispatch no longer clears the outer guard.

## Plugin archive installation

[PluginManager](../Dalamud/Plugin/Internal/PluginManager.cs) hardens repository plugin installation and updates:

- Each ZIP extracts into a fresh staging directory. Rooted entry names are rejected. Before writing an entry, the installer requires its canonical destination to be strictly inside the canonical staging root, using an ordinal comparison that includes the trailing directory separator.
- Empty root directory markers from standard and legacy Windows ZIP writers are ignored without writing.
- The staged manifest is validated and updated with local installation metadata before the destination version directory is recreated. Archive or manifest rejection leaves existing files in that directory untouched.
- The installer attempts to remove staging on exit. If an exception escapes after the destination is recreated, the installer attempts to remove the new version and falls back to the existing `.broken` marker if removal fails. The installer does not roll back the previous files.

## Developer plugin location settings

[DevPluginsSettingsEntry](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginsSettingsEntry.cs) replaces per-frame DLL/manifest filesystem checks with [DevPluginPathValidationCache](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginPathValidationCache.cs) and keeps editing state in [DevPluginLocationEditor](../Dalamud/Interface/Internal/Windows/Settings/Widgets/DevPluginLocationEditor.cs):

- DLL and sibling `.json` existence checks run on background workers, with at most two running probes per cache. Drawing, validity checks, and Save consume cached state without waiting for filesystem I/O.
- Observations refresh after one second from worker completion while the widget is drawn; previous observations remain visible during refresh. Reset, removal, and resubmission reject late results. Running probes retain their slots until completion, including after invalidation.
- Draft text stays separate from accepted paths. Enter submits a replacement for a fresh check; success requires filesystem validation and a duplicate check against the current accepted locations. Rejection restores the accepted input and retains feedback.
- Editing again, cancelling, removing a row, or reloading settings prevents outstanding submissions from committing. Stable row identities and input revision IDs restore text retained by native ImGui after rejected or discarded edits.
- [SettingsWindow](../Dalamud/Interface/Internal/Windows/Settings/SettingsWindow.cs) advances pending submissions even when tabs, search, or disabled developer mode hide the field. Save remains blocked until submitted replacements resolve or are cancelled; ordinary filesystem warnings do not block it.
- Adding a location still checks only syntax and duplicates, allowing paths whose DLL/manifest do not exist yet. Paths require a rooted path and exact lowercase `.dll` extension. Additions retain case-insensitive duplicate checks; edits and warnings use ordinal comparison without normalization.

## Module-cache refactor

[CurrentProcessModules](../Dalamud/Support/CurrentProcessModules.cs) replaces its explicit static backing field with property backing storage and clarifies the cache/invalidation documentation.

## Native crash handler and tooling

- The crash handler's private [miniz header](../DalamudCrashHandler/miniz.h) disables unused stdio-based ZIP APIs with `MINIZ_NO_STDIO`. Troubleshooting-pack exports continue to use callback and memory APIs.
- The standalone SRELL [sample](../lib/srell3_009/misc/sample01.cpp) and [Unicode generator](../lib/srell3_009/unicode/updataout.cpp) match diagnostic format specifiers to their argument types. These changes do not modify the regex engine used by Boot.

## Build and dependencies

| Change | Effect |
| --- | --- |
| `tools/find-cmake.cmd`: `vswhere -products *` | Includes standalone Visual Studio Build Tools in CMake discovery. |
| `sqlite-net-pcl`: **1.9.172 -> 1.11.285** | Updates the database dependency/native packaging graph to SQLitePCLRaw 3.0.3 and SourceGear.sqlite3 3.53.3. |
| Injector direct `System.Security.Cryptography.Pkcs` **8.0.2** | Overrides PeNet's transitive 8.0.1 dependency. |
| Standalone testbed direct `Newtonsoft.Json` **13.0.4** | Overrides the old 9.0.1 resolution through Veldrid in the project that disables central package management. |

## Fork identity and documentation

- README and About/Changelog windows identify **Dalamud Plus / ConfoundedHermit/DalamudPlus** and direct fork support to its issue tracker.
- CODEOWNERS changes from the upstream maintainer group to `@ConfoundedHermit`.
- The contribution policy accepts AI-assisted contributions with contributor responsibility, replacing upstream's prohibition.
- README replaces an obsolete component entry and adds build/test, release ZIP/checksum, injection/directory-override, Wine, and launcher-reversion instructions.
- New bug/feature issue forms collect reproduction/use cases, fork tag/commit, launcher/host, GPU/driver, frame generation, ReShade/overlays, plugin details, and supporting logs.
- New [FORK-MAINTENANCE.md](FORK-MAINTENANCE.md) defines upstream mirror `master`, fork development/release `main`, upstream ingestion, automation settings, and release handling.

## CI and release automation

### Build CI

[Build CI](../.github/workflows/main.yml) uses explicit read-only repository permissions and removes upstream certificate signing, attestation, and distribution-repository deployment. The PR API-compatibility job moves from .NET 7 to .NET 10.0.100. Checkout steps across workflows are pinned to checkout v4.3.1 by SHA.

Debug and Release jobs record the selected .NET environment and run VSTest crash-blame diagnostics with mini dumps, normal console logging, and TRX results under `TestResults`. ProcDump setup is best-effort, with standard blame diagnostics retained if setup fails. Failed jobs upload per-configuration results and matching `cimgui`, `cimplot`, and `cimguizmo` DLLs/PDBs as diagnostic artifacts retained for seven days.

### Release tags and packaging

[tools/release.ps1](../tools/release.ps1) creates one local annotated date tag on clean `main`, replacing automatic version edits, commits, and pushing. Tags use `dalamud-plus/vYYYYMMDD` with an optional positive same-day sequence. The helper checks calendar dates and existing tag names and reads `DalamudVersion` from `Dalamud/Dalamud.csproj` for the annotation.

New [release.yml](../.github/workflows/release.yml) handles published fork releases. It checks tag/checkout identity and fork/main history, builds/tests Release, creates the hash manifest, checks required bundle files, and packages `bin/Release` contents at the ZIP root. It uploads `Dalamud-win-x64.zip` and its SHA-256 companion using job-scoped write permission. Reruns can replace matching assets with `--clobber`.

### Changelogs

[Changelog generation](../.github/generate_changelog.py) changes from latest-numeric-tag/associated-PR queries and Discord posting to offline Git generation for an explicit fork tag. It accepts an ancestral previous tag or selects the nearest reachable earlier fork release. Direct and merge commits include authors and commit/compare links, with escaped subjects/authors.

Release-note publication replaces only a marked generated section and preserves handwritten text. Tag pushes/manual dispatch produce Markdown artifacts; published releases use a separate write-permission job to update notes. PR API queries, the `requests` dependency, and Discord webhook publication are removed.

### Upstream integration

New [upstream-sync.yml](../.github/workflows/upstream-sync.yml) and [sync_upstream.py](../.github/sync_upstream.py) maintain the clean upstream mirror and open integration PRs into `main`. They fetch tips without tags, stop on mirror divergence or merge conflicts, prepare a merge on a detached checkout, and publish the mirror/candidate branch through a non-forcing atomic push. Candidate branches identify the source revision pair, and existing closed PRs for that pair are respected.

The fork imported upstream **15.0.4.1** on 2026-11-19 (`3bb250ae6`), **15.0.4.2** on 2026-12-01 (`bc2ec5942`), and **15.0.4.3** on 2026-12-12 (`937dc9dba`). The plugin API level remains 15. The [maintenance guide](FORK-MAINTENANCE.md#ingest-upstream-changes) directs manual conflict resolution to a separate integration branch and draft PR. Landing it with a merge commit preserves the imported upstream history.

### Dependency updates and backups

[Submodule automation](../tools/update-fork-submodule.py) replaces forced master-targeting branches with detached worktrees and immutable update branches targeting fork `main`. It can update ClientStructs or Lumina.Excel and opens PRs for those updates. Scheduled runs require `ENABLE_SUBMODULE_UPDATES=true`.

[Backup automation](../tools/mirror-fork.py) replaces unconditional daily forced pushes to upstream forge mirrors with optional fork-owned GitLab/Codeberg destinations. Pushes are atomic per destination, without forcing or deleting refs. Scheduled runs require `ENABLE_MIRROR_BACKUP=true` and configured destinations/keys.

Upstream sync, dependency updates, and backups run on six-hour schedules, with manual dispatch available. `tag-build.yml` and `rollup.yml` are removed from `main`, retiring automatic numeric tagging and the upstream `api16` rollup.

## Regression-test additions

New fixtures cover snapshot allocation/resize, backend construction/admission, draw-list and texture dispatch synchronization, secondary-viewport presentation, native-presentation lock handoff, callback draining, asynchronous shutdown, ReShade registration lifetime, NvPresent forwarding decoding, duplicate hooks, and addon dispatch. A shared presentation fixture supplies controlled swap-chain/backend behavior.

[Presentation tests](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.cs) cover one-shot callbacks over changing back buffers, live blur between layers, direct replay fallback, and independent viewport and scissor restoration. [Renderer tests](../Dalamud.Test/Interface/SecondaryViewportPresentationTests.RendererDetails.cs) exercise the layer limit and delayed retry after allocation failure.

Frame timing fixtures cover [session and history bounds](../Dalamud.Test/Utility/FrameTimingRecorderTests.cs), [capture deadlines](../Dalamud.Test/Utility/FrameTimingCaptureDeadlineTests.cs), [automatic export](../Dalamud.Test/Utility/FrameTimingAutomaticExportTests.cs), [plugin attribution](../Dalamud.Test/Game/FrameTimingPluginTests.cs), [GPU query lifetime](../Dalamud.Test/Utility/FrameTimingGpuPoolTests.cs), [saved comparisons](../Dalamud.Test/Interface/FrameTimingMonitorComparisonTests.cs), and [sanitized files](../Dalamud.Test/Utility/FrameTimingSanitizedFileTests.cs).

The blocking simulated ReShade dispatcher uses a dedicated long-running task instead of `Task.Run`, preventing ThreadPool contention from delaying its paused callback.

New `DevPluginPathValidationCacheTests`, `DevPluginLocationEditorTests`, and `DevPluginPathInputTests` cover bounded/background checks, stale observations, invalidation and queue order, submitted-edit acceptance/rejection, cancellation and duplicates, hidden fields, and native ImGui input restoration.

Cache test coordination uses dedicated driver threads, and editor/shutdown coordinators await progress signals so shared ThreadPool probes and unload work can run on constrained runners. [Dalamud.Test.csproj](../Dalamud.Test/Dalamud.Test.csproj) always refreshes the three native ImGui binding DLLs from the current configuration's build outputs. Commit `07df6f342` records 355 passing tests in Release and Debug, with Debug limited to two logical processors; the earlier hosted Release access violation remains unresolved in that record.

New [archive extraction](../Dalamud.Test/Plugin/PluginArchiveExtractionTests.cs), [path validation](../Dalamud.Test/Plugin/PluginArchivePathValidationTests.cs), and [install failure](../Dalamud.Test/Plugin/PluginArchiveInstallFailureTests.cs) fixtures cover ZIP layout compatibility, containment checks, preservation of an existing version on manifest rejection, and cleanup after a load exception.
