using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.Internal;
using Dalamud.Utility;

using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Textures.TextureWraps.Internal;

/// <summary>A texture wrap that is created from an <see cref="IUnknown"/>.</summary>
internal sealed unsafe class UnknownTextureWrap : IDalamudTextureWrap, IDeferredDisposable
{
    private IntPtr imGuiHandle;
    private TrackedView? trackedView;

    /// <summary>Initializes a new instance of the <see cref="UnknownTextureWrap"/> class.</summary>
    /// <param name="unknown">The pointer to <see cref="IUnknown"/> that is suitable for use with
    /// <see cref="IDalamudTextureWrap.Handle"/>.</param>
    /// <param name="width">The width of the texture.</param>
    /// <param name="height">The height of the texture.</param>
    /// <param name="callAddRef">If <c>true</c>, call <see cref="IUnknown.AddRef"/>.</param>
    public UnknownTextureWrap(IUnknown* unknown, int width, int height, bool callAddRef)
    {
        ObjectDisposedException.ThrowIf(unknown is null, typeof(IUnknown));
        this.imGuiHandle = (nint)unknown;
        this.Width = width;
        this.Height = height;
        if (callAddRef)
            unknown->AddRef();
    }

    /// <summary>Finalizes an instance of the <see cref="UnknownTextureWrap"/> class.</summary>
    ~UnknownTextureWrap() => this.Dispose(false);

    /// <inheritdoc/>
    public ImTextureID Handle =>
        this.imGuiHandle == nint.Zero
            ? throw new ObjectDisposedException(nameof(UnknownTextureWrap))
            : new ImTextureID(this.imGuiHandle);

    /// <inheritdoc/>
    public int Width { get; }

    /// <inheritdoc/>
    public int Height { get; }

    /// <inheritdoc/>
    public IDalamudTextureWrap CreateWrapSharingLowLevelResource()
    {
        var tracked = Volatile.Read(ref this.trackedView);
        if (tracked is null)
            return new UnknownTextureWrap((IUnknown*)this.Handle.Handle, this.Width, this.Height, true);

        lock (tracked)
        {
            var copy = new UnknownTextureWrap((IUnknown*)this.Handle.Handle, this.Width, this.Height, true);
            tracked.Owners++;
            copy.trackedView = tracked;
            return copy;
        }
    }

    /// <summary>Queues the texture for disposal through frame retirement.</summary>
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{nameof(UnknownTextureWrap)}({Service<TextureManager>.GetNullable()?.GetBlame(this)?.Name ?? $"{this.imGuiHandle:X}"})";

    /// <summary>Actually dispose the wrapped texture.</summary>
    void IDeferredDisposable.RealDispose()
    {
        var handle = Interlocked.Exchange(ref this.imGuiHandle, nint.Zero);
        if (handle == nint.Zero)
            return;

        if (Volatile.Read(ref this.trackedView) is { } tracked)
        {
            lock (tracked)
                tracked.Owners--;
        }

        ((IUnknown*)handle)->Release();
    }

    /// <summary>Starts tracking the lifetime of this view and subsequent shared copies.</summary>
    /// <returns>The shared lifetime, or null if disposal won registration.</returns>
    internal TrackedView? TrackView()
    {
        var created = new TrackedView(this.imGuiHandle);
        var tracked = Interlocked.CompareExchange(ref this.trackedView, created, null) ?? created;
        return Volatile.Read(ref this.imGuiHandle) == 0 ? null : tracked;
    }

    private void Dispose(bool disposing)
    {
        if (disposing && Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } manager)
            manager.EnqueueDeferredDispose(this);
        else
            ((IDeferredDisposable)this).RealDispose();
    }

    /// <summary>Allows a diagnostic preview to acquire the view while any tracked wrap still owns it.</summary>
    internal sealed class TrackedView(nint handle)
    {
        /// <summary>Gets or sets the live wrap count under the shared view lock.</summary>
        internal int Owners { get; set; } = 1;

        /// <summary>Acquires a reference without keeping the tracked resource alive between previews.</summary>
        /// <returns>An owned reference, or null after the last wrap releases the view.</returns>
        internal IUnknown* TryAcquire()
        {
            lock (this)
            {
                if (this.Owners == 0)
                    return null;

                var view = (IUnknown*)handle;
                view->AddRef();
                return view;
            }
        }
    }
}
