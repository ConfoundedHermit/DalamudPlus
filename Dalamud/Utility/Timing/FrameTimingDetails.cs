using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Dalamud.Utility.Timing;

// These numeric codes are persisted in collector 5. Append new codes without renumbering existing ones.

/// <summary>Opt-in capture groups. All include construction and callback ancestry.</summary>
[Flags]
internal enum DetailGroup : ushort
{
    /// <summary>Record Summary data only.</summary>
    None = 0,

    /// <summary>Follow frame construction, snapshot publication and presentation.</summary>
    Construction = 1,

    /// <summary>Observe individual Draw and Update handlers.</summary>
    Plugins = 2,

    /// <summary>Trace callback layers, geometry uploads and custom callbacks.</summary>
    Renderer = 4,

    /// <summary>Measure graphics lock acquisition, ownership and device protection.</summary>
    Synchronization = 8,

    /// <summary>Link work queued before and after rendering to its execution.</summary>
    Queue = 16,

    /// <summary>Track deferred cleanup from request to invocation.</summary>
    Retirement = 32,

    /// <summary>Measure viewport copies and texture readbacks.</summary>
    Readback = 64,

    /// <summary>Time built-in blur commands.</summary>
    Blur = 128,

    /// <summary>Track secondary viewport submissions and their age.</summary>
    Secondary = 256,

    /// <summary>Combine construction, plugin, renderer and synchronization probes.</summary>
    Core = Construction | Plugins | Renderer | Synchronization,

    /// <summary>Enable every CPU contributor probe.</summary>
    All = Core | Queue | Retirement | Readback | Blur | Secondary,
}

/// <summary>The observed boundary. Each invocation has its own ID, including recursive calls.</summary>
internal enum DetailPhase : byte
{
    /// <summary>No contributor boundary was selected.</summary>
    None,

    /// <summary>The full framework update detour.</summary>
    FrameworkUpdate,

    /// <summary>Managed update work and event dispatch.</summary>
    FrameworkManagedTick,

    /// <summary>The original native framework update.</summary>
    FrameworkNativeUpdate,

    /// <summary>The kernel Present detour including restoration of the framework guard.</summary>
    KernelPresent,

    /// <summary>The original kernel Present call.</summary>
    KernelNativePresent,

    /// <summary>One DXGI detour or ReShade callback.</summary>
    OverlayCallback,

    /// <summary>Construction and publication of one UI frame.</summary>
    Step,

    /// <summary>Frame setup and UI construction callbacks.</summary>
    UiBuild,

    /// <summary>Finalizing draw data in <c>ImGui.Render()</c>.</summary>
    UiFinalize,

    /// <summary>Updating ImGui platform windows.</summary>
    Platform,

    /// <summary>Copying main viewport draw data into the replay snapshot.</summary>
    SnapshotCopy,

    /// <summary>Processing secondary viewports during Step.</summary>
    SecondaryWork,

    /// <summary>Drawing one secondary viewport.</summary>
    SecondaryDraw,

    /// <summary>The native Present call for one secondary viewport.</summary>
    SecondaryPresent,

    /// <summary>Dispatching post-copy callbacks and retiring resources.</summary>
    Retirement,

    /// <summary>Publishing a snapshot for main viewport replay.</summary>
    Publication,

    /// <summary>Main render admission, snapshot checks and replay.</summary>
    MainRender,

    /// <summary>One renderer invocation for the published snapshot.</summary>
    MainReplay,

    /// <summary>Dispatching a plugin's Draw event.</summary>
    PluginDraw,

    /// <summary>Invoking one subscribed Draw handler.</summary>
    PluginDrawHandler,

    /// <summary>Invoking one plugin Update handler.</summary>
    PluginUpdateHandler,

    /// <summary>Invoking a framework Update handler outside a plugin scope.</summary>
    FrameworkUpdateHandler,

    /// <summary>Capturing custom callback output for repeated presentation.</summary>
    CaptureCallbacks,

    /// <summary>Scanning draw commands for callback ranges separated by blur.</summary>
    ScanCallbacks,

    /// <summary>Preparing the resources for all callback layers.</summary>
    PrepareLayers,

    /// <summary>Creating or reusing the callback layer shader.</summary>
    LayerShader,

    /// <summary>Creating or reusing one callback layer's resources.</summary>
    LayerResource,

    /// <summary>Rendering the snapshot into callback layers.</summary>
    CaptureRender,

    /// <summary>Drawing one range into a callback layer.</summary>
    LayerDraw,

    /// <summary>Invoking a custom ImGui draw callback.</summary>
    CustomCallback,

    /// <summary>Compositing one cached layer into the output.</summary>
    CompositeLayer,

    /// <summary>Uploading draw geometry and projection data.</summary>
    UploadGeometry,

    /// <summary>Reusing geometry from the capture pass.</summary>
    ReuseGeometry,

    /// <summary>Growing the vertex buffer.</summary>
    GrowVertices,

    /// <summary>Growing the index buffer.</summary>
    GrowIndices,

    /// <summary>Mapping the vertex buffer for upload.</summary>
    MapVertices,

    /// <summary>Mapping the index buffer for upload.</summary>
    MapIndices,

    /// <summary>Copying vertices and indices into mapped buffers.</summary>
    CopyGeometry,

    /// <summary>Mapping the projection constant buffer.</summary>
    MapProjection,

    /// <summary>Unmapping a buffer after upload.</summary>
    UnmapGeometry,

    /// <summary>Executing a built-in blur command.</summary>
    Blur,

    /// <summary>Waiting to enter the framework guard.</summary>
    FrameworkWait,

    /// <summary>Attempting nonblocking framework admission.</summary>
    FrameworkTry,

    /// <summary>Owning the framework guard between acquisition and release.</summary>
    FrameworkHold,

    /// <summary>Restoring framework guard recursion after native Present.</summary>
    FrameworkReacquire,

    /// <summary>Waiting for the interface render lock.</summary>
    InterfaceRenderWait,

    /// <summary>Holding the interface render lock.</summary>
    InterfaceRenderHold,

    /// <summary>Waiting for the backend render lock.</summary>
    BackendRenderWait,

    /// <summary>Holding the backend render lock.</summary>
    BackendRenderHold,

    /// <summary>Waiting for shared access to the snapshot.</summary>
    SnapshotReadWait,

    /// <summary>Holding shared access to the snapshot.</summary>
    SnapshotReadHold,

    /// <summary>Waiting for exclusive access to the snapshot.</summary>
    SnapshotWriteWait,

    /// <summary>Holding exclusive access to the snapshot.</summary>
    SnapshotWriteHold,

    /// <summary>Entering the native D3D11 multithread guard.</summary>
    DeviceEnter,

    /// <summary>Owning the native device guard until <c>Leave()</c>.</summary>
    DeviceHold,

    /// <summary>Setting automatic D3D11 multithread protection while holding the guard.</summary>
    DeviceProtection,

    /// <summary>Attempting to read a viewport back buffer.</summary>
    ViewportReadback,

    /// <summary>Queueing work to run before main replay.</summary>
    EnqueueBefore,

    /// <summary>Queueing work to run after main replay.</summary>
    EnqueueAfter,

    /// <summary>Executing one action queued before main replay.</summary>
    ExecuteBefore,

    /// <summary>Executing one action queued after main replay.</summary>
    ExecuteAfter,

    /// <summary>Requesting deferred cleanup after a frame retires.</summary>
    RetireRequest,

    /// <summary>Invoking one deferred cleanup action.</summary>
    RetireAction,

    /// <summary>Moving a pending action into the next retirement batch.</summary>
    RetirePromotion,

    /// <summary>Checking and submitting one secondary viewport.</summary>
    SecondaryViewport,

    /// <summary>Reading texture data into CPU memory.</summary>
    ReadbackTexture,

    /// <summary>Mapping a texture subresource for CPU access.</summary>
    ReadbackMap,

    /// <summary>Copying data from a mapped texture subresource.</summary>
    ReadbackCopy,

    /// <summary>Unmapping a texture subresource after reading.</summary>
    ReadbackUnmap,

    /// <summary>Copying viewport contents into a texture.</summary>
    ViewportCopy,
}

/// <summary>The observed outcome, or Unknown until a return is published.</summary>
internal enum DetailResult : byte
{
    /// <summary>No return was observed before cutoff.</summary>
    Unknown,

    /// <summary>The operation returned normally.</summary>
    Completed,

    /// <summary>The operation reported failure or unwound with an exception.</summary>
    Failed,

    /// <summary>Shutdown prevented further work.</summary>
    Shutdown,

    /// <summary>A nonblocking lock attempt failed.</summary>
    Contended,

    /// <summary>The presentation was a DXGI test call.</summary>
    Test,

    /// <summary>The presentation targeted a different output.</summary>
    OtherTarget,

    /// <summary>The rendering backend was not ready.</summary>
    BackendUnavailable,

    /// <summary>Rendering was suspended.</summary>
    Suspended,

    /// <summary>No published snapshot was available for replay.</summary>
    MissingSnapshot,

    /// <summary>The operation was ineligible to run.</summary>
    Skipped,

    /// <summary>The callback capture retry interval had not elapsed.</summary>
    Deferred,

    /// <summary>Draw data or display dimensions were invalid.</summary>
    Invalid,

    /// <summary>The scan found no custom callbacks to capture.</summary>
    NoCallbacks,

    /// <summary>The number of callback ranges exceeded the layer budget.</summary>
    LayerLimit,

    /// <summary>Layer preparation failed and required direct replay.</summary>
    ResourceFallback,

    /// <summary>Geometry upload failed and invalidated the layers.</summary>
    GeometryFallback,

    /// <summary>The operation created a resource.</summary>
    Created,

    /// <summary>The operation reused an existing resource.</summary>
    Reused,

    /// <summary>UI visibility or plugin state prevented Draw dispatch.</summary>
    Suppressed,

    /// <summary>No handler was subscribed.</summary>
    NoHandler,

    /// <summary>The device guard required no protection change.</summary>
    Bypassed,

    /// <summary>The native multithread guard was unavailable.</summary>
    Unavailable,
}

/// <summary>The renderer path that actually executed the operation.</summary>
internal enum DetailPass : byte
{
    /// <summary>No renderer pass was identified.</summary>
    Unknown,

    /// <summary>Drawing the main snapshot directly.</summary>
    Direct,

    /// <summary>Drawing a secondary viewport.</summary>
    Secondary,

    /// <summary>Capturing the full frame in one layer.</summary>
    CaptureWhole,

    /// <summary>Capturing separate ranges around blur commands.</summary>
    CaptureSegmented,

    /// <summary>Compositing the cached full frame.</summary>
    CompositeWhole,

    /// <summary>Compositing cached ranges around blur commands.</summary>
    CompositeSegmented,
}

/// <summary>Only the load identity and a bounded label can outlive a plugin registration.</summary>
internal readonly record struct DetailOwner(string Label, long Generation)
{
    /// <summary>The maximum number of UTF-16 code units in a label.</summary>
    internal const int MaxLabelLength = 96;
}

/// <summary>An independently published entry and the return, if observed before cutoff.</summary>
/// <remarks>
/// Parent and root describe synchronous nesting. Link identifies a submission, or the corresponding
/// Summary invocation for callback roots and renderer entries. Zero denotes an unknown identity.
/// Source and role identify the enclosing callback at entry, even if its return uses a different route.
/// Owner is one-based, with 0 unknown, -1 ambiguous, -2 unmapped and -3 unloaded. Ordinal and
/// layer are -1 when unknown. Value and Count are phase-specific results of completed operations.
/// </remarks>
internal readonly record struct DetailRecord(
    long Id, long ParentId, long RootId, long StartTick, long EndTick, long SnapshotId, long Link,
    int ThreadId, int EndThreadId, uint Target, int Ordinal, int Layer, int Owner, int Value, int Count,
    DetailPhase Phase, FrameTimingSource Source, DetailPass Pass, DetailResult Result, FrameTimingRole Role = default);

/// <summary>The retained detail window. A pending write can hide a return, unlike an evicted completed pair.</summary>
internal sealed record FrameTimingDetails(
    DetailGroup Groups, ImmutableArray<DetailRecord> Records, ImmutableArray<DetailOwner> Owners,
    long Dropped, long Evicted, int Pending, long RetainedFromTick, long Unmapped)
{
    /// <summary>Compares operation IDs and hashes both halves of each ID for capture indexes.</summary>
    internal static readonly IEqualityComparer<long> IdComparer = EqualityComparer<long>.Create(
        static (a, b) => a == b, static id => HashCode.Combine((int)id, (int)(id >> 32)));
}
