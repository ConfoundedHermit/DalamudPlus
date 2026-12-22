using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Internal;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Textures.TextureWraps.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;
using Dalamud.Storage.Assets;
using Dalamud.Utility;

using TerraFX.Interop;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Interface.Textures.Internal;

/// <summary>Service responsible for loading and disposing ImGui texture wraps.</summary>
internal sealed partial class TextureManager
{
    /// <summary>A wrapper for underlying texture2D resources.</summary>
    public interface IBlameableDalamudTextureWrap : IDalamudTextureWrap
    {
        /// <summary>Gets the address of the native resource.</summary>
        nint ResourceAddress { get; }

        /// <summary>Gets the name of the underlying resource of this texture wrap.</summary>
        string Name { get; }

        /// <summary>Gets the format of the texture.</summary>
        DXGI_FORMAT Format { get; }

        /// <summary>Gets the list of owner plugins.</summary>
        List<LocalPlugin> OwnerPlugins { get; }

        /// <summary>Gets the raw image specification.</summary>
        RawImageSpecification RawSpecs { get; }

        /// <summary>Gets a value indicating whether the resource has released its tag.</summary>
        bool IsReleased { get; }

        /// <summary>Gets or sets the texture window's row position, independent of sweep compaction.</summary>
        int DisplayIndex { get; set; }

        /// <summary>Acquires the tracked preview for export, without substituting a placeholder.</summary>
        /// <returns>An owned view, or null if the original resource is no longer available.</returns>
        IDalamudTextureWrap? TrySharePreview();

        /// <summary>Retires the current preview if its deadline has passed.</summary>
        /// <remarks>Called under <see cref="TextureTracker.BlameTrackerLock"/>.</remarks>
        /// <param name="now">The tick count, or <see cref="long.MaxValue"/> to force retirement.</param>
        void RetirePreview(long now);
    }

    /// <summary>Gets the tracked textures and their preview lifetime.</summary>
    internal TextureTracker BlameTracker { get; } = new();

    /// <summary>Gets the blame for a texture wrap.</summary>
    /// <param name="textureWrap">The texture wrap.</param>
    /// <returns>The blame, if it exists.</returns>
    public unsafe IBlameableDalamudTextureWrap? GetBlame(IDalamudTextureWrap textureWrap)
    {
        using var wrapAux = new WrapAux(textureWrap, true);
        return BlameTag.Get(wrapAux.ResPtr);
    }

    /// <summary>Puts a plugin on blame for a texture.</summary>
    /// <param name="textureWrap">The texture.</param>
    /// <param name="ownerPlugin">The plugin.</param>
    /// <returns>Same <paramref name="textureWrap"/>.</returns>
    public unsafe IDalamudTextureWrap Blame(IDalamudTextureWrap textureWrap, LocalPlugin? ownerPlugin)
    {
        if (!this.dalamudConfiguration.UseTexturePluginTracking)
            return textureWrap;

        try
        {
            if (textureWrap.Handle.IsNull)
                return textureWrap;
        }
        catch (ObjectDisposedException)
        {
            return textureWrap;
        }

        using var wrapAux = new WrapAux(textureWrap, true);
        var blame = BlameTag.GetOrCreate(wrapAux.ResPtr, textureWrap, this.BlameTracker, out var isNew);

        if (ownerPlugin is not null)
        {
            lock (blame.OwnerPlugins)
                blame.OwnerPlugins.Add(ownerPlugin);
        }

        if (isNew)
            this.BlameTracker.Add(blame);

        return textureWrap;
    }

    /// <summary>Sets the blame name for a texture.</summary>
    /// <param name="textureWrap">The texture.</param>
    /// <param name="name">The name.</param>
    /// <returns>Same <paramref name="textureWrap"/>.</returns>
    public unsafe IDalamudTextureWrap BlameSetName(IDalamudTextureWrap textureWrap, string name)
    {
        if (!this.dalamudConfiguration.UseTexturePluginTracking)
            return textureWrap;

        try
        {
            if (textureWrap.Handle.IsNull)
                return textureWrap;
        }
        catch (ObjectDisposedException)
        {
            return textureWrap;
        }

        using var wrapAux = new WrapAux(textureWrap, true);
        var blame = BlameTag.GetOrCreate(wrapAux.ResPtr, textureWrap, this.BlameTracker, out var isNew);
        blame.Name = name.Length <= 1024 ? name : $"{name[..1024]}...";

        if (isNew)
            this.BlameTracker.Add(blame);

        return textureWrap;
    }

    private void BlameTrackerUpdate(IFramework unused) => this.BlameTracker.Update(Environment.TickCount64);

    /// <summary>Maintains a finite sweep independently of arrivals and diagnostic sorting.</summary>
    internal sealed class TextureTracker
    {
        /// <summary>Maximum number of entries examined in one framework update.</summary>
        internal const int VisitsPerUpdate = 256;

        private readonly List<IBlameableDalamudTextureWrap> entries = [];
        private int cursor;
        private int end;

        /// <summary>Gets the lock protecting membership, sweep position and preview ownership.</summary>
        internal Lock BlameTrackerLock { get; } = new();

        /// <summary>Gets the tracked entries. Read only while holding <see cref="BlameTrackerLock"/>.</summary>
        internal IReadOnlyList<IBlameableDalamudTextureWrap> Entries => this.entries;

        /// <summary>Gets a value indicating whether the tracker has stopped accepting entries and previews.</summary>
        internal bool Closed { get; private set; }

        /// <summary>Registers a new tag for the next sweep.</summary>
        /// <param name="entry">The newly attached tag.</param>
        internal void Add(IBlameableDalamudTextureWrap entry)
        {
            using var scope = this.BlameTrackerLock.EnterScope();
            if (!this.Closed)
                this.entries.Add(entry);
        }

        /// <summary>Visits each of N stable entries once every ceiling(N / limit) updates.</summary>
        /// <param name="now">The current tick count.</param>
        /// <param name="limit">The visit allowance, including removals.</param>
        internal void Update(long now, int limit = VisitsPerUpdate)
        {
            using var scope = this.BlameTrackerLock.EnterScope();
            if (this.cursor == this.end)
            {
                this.cursor = 0;
                this.end = this.entries.Count;
            }

            for (var visits = 0; visits < limit && this.cursor < this.end; visits++)
            {
                var entry = this.entries[this.cursor];
                var released = entry.IsReleased;
                entry.RetirePreview(released ? long.MaxValue : now);
                if (!released)
                {
                    this.cursor++;
                    continue;
                }

                // Revisit the last unswept entry in this slot. Keep arrivals beyond the
                // shrinking boundary so even a stream of dead tags cannot extend the sweep.
                this.entries[this.cursor] = this.entries[--this.end];
                this.entries[this.end] = this.entries[^1];
                this.entries.RemoveAt(this.entries.Count - 1);
            }
        }

        /// <summary>Stops tracking and retires every preview without waiting for another update.</summary>
        internal void Close()
        {
            using var scope = this.BlameTrackerLock.EnterScope();
            this.Closed = true;
            foreach (var entry in this.entries)
                entry.RetirePreview(long.MaxValue);
            // A native resource may keep its tag and this tracker alive after shutdown.
            this.entries.Clear();
            this.entries.TrimExcess();
            this.cursor = this.end = 0;
        }
    }

    /// <summary>A COM object that works by tagging itself to a DirectX resource. When the resource destructs, it will
    /// also release our instance of the tag, letting us know that it is no longer being used, and can be evicted from
    /// our tracker.</summary>
    [Guid("2c3809e4-4f22-4c50-abde-4f22e5120875")]
    private sealed unsafe class BlameTag : IUnknown.Interface, IRefCountable, IBlameableDalamudTextureWrap
    {
        private static readonly Guid MyGuid = typeof(BlameTag).GUID;

        private readonly TextureTracker tracker;
        private readonly UnknownTextureWrap.TrackedView? trackedView;
        private readonly WeakReference<IDalamudTextureWrap>? source;
        private readonly nint[] comObject;
        private readonly IUnknown.Vtbl<IUnknown> vtbl;
        private readonly D3D11_TEXTURE2D_DESC desc;

        private ID3D11Texture2D* tex2D;
        private GCHandle gchThis;
        private GCHandle gchComObject;
        private GCHandle gchVtbl;
        private int refCount;

        private ComPtr<ID3D11ShaderResourceView> srvDebugPreview;
        private long srvDebugPreviewExpiryTick;

        private BlameTag(IUnknown* trackWhat, IDalamudTextureWrap source, TextureTracker tracker)
        {
            this.tracker = tracker;
            if (source is UnknownTextureWrap immutable)
                this.trackedView = immutable.TrackView();
            else
                this.source = new(source);
            try
            {
                fixed (Guid* piid = &IID.IID_ID3D11Texture2D)
                fixed (ID3D11Texture2D** ppTex2D = &this.tex2D)
                    trackWhat->QueryInterface(piid, (void**)ppTex2D).ThrowOnError();

                fixed (D3D11_TEXTURE2D_DESC* pDesc = &this.desc)
                    this.tex2D->GetDesc(pDesc);

                this.comObject = new nint[2];

                this.vtbl.QueryInterface = &QueryInterfaceStatic;
                this.vtbl.AddRef = &AddRefStatic;
                this.vtbl.Release = &ReleaseStatic;

                this.gchThis = GCHandle.Alloc(this);
                this.gchVtbl = GCHandle.Alloc(this.vtbl, GCHandleType.Pinned);
                this.gchComObject = GCHandle.Alloc(this.comObject, GCHandleType.Pinned);
                this.comObject[0] = this.gchVtbl.AddrOfPinnedObject();
                this.comObject[1] = GCHandle.ToIntPtr(this.gchThis);
                this.refCount = 1;
            }
            catch
            {
                this.refCount = 0;
                if (this.gchComObject.IsAllocated)
                    this.gchComObject.Free();
                if (this.gchVtbl.IsAllocated)
                    this.gchVtbl.Free();
                if (this.gchThis.IsAllocated)
                    this.gchThis.Free();
                this.tex2D->Release();
                throw;
            }

            try
            {
                fixed (Guid* pMyGuid = &MyGuid)
                    this.tex2D->SetPrivateDataInterface(pMyGuid, this).ThrowOnError();
            }
            finally
            {
                // We don't own this.
                this.tex2D->Release();

                // If the try block above failed, then we will dispose ourselves right away.
                // Otherwise, we are transferring our ownership to the device child tagging system.
                this.Release();
            }

            return;

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
            static int QueryInterfaceStatic(IUnknown* pThis, Guid* riid, void** ppvObject) =>
                ToManagedObject(pThis)?.QueryInterface(riid, ppvObject) ?? E.E_UNEXPECTED;

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
            static uint AddRefStatic(IUnknown* pThis) => (uint)(ToManagedObject(pThis)?.AddRef() ?? 0);

            [UnmanagedCallersOnly(CallConvs = [typeof(CallConvMemberFunction)])]
            static uint ReleaseStatic(IUnknown* pThis) => (uint)(ToManagedObject(pThis)?.Release() ?? 0);
        }

        /// <inheritdoc cref="INativeGuid.NativeGuid"/>
        public static Guid* NativeGuid => (Guid*)Unsafe.AsPointer(ref Unsafe.AsRef(in MyGuid));

        /// <inheritdoc/>
        public List<LocalPlugin> OwnerPlugins { get; } = [];

        /// <inheritdoc/>
        public bool IsReleased => Volatile.Read(ref this.refCount) == 0;

        /// <inheritdoc/>
        public int DisplayIndex { get; set; } = -1;

        /// <inheritdoc/>
        public nint ResourceAddress => (nint)this.tex2D;

        /// <inheritdoc/>
        public string Name { get; set; } = "<unnamed>";

        /// <inheritdoc/>
        public DXGI_FORMAT Format => this.desc.Format;

        /// <inheritdoc/>
        public RawImageSpecification RawSpecs => new(
            (int)this.desc.Width,
            (int)this.desc.Height,
            (int)this.desc.Format,
            0);

        /// <inheritdoc/>
        public ImTextureID Handle
        {
            get
            {
                using (this.tracker.BlameTrackerLock.EnterScope())
                {
                    if (this.TryRefreshPreview())
                        return new ImTextureID(this.srvDebugPreview.Get());
                }

                // Loading a cold placeholder can itself register a texture.
                return Service<DalamudAssetManager>.Get().Empty4X4.Handle;
            }
        }

        /// <inheritdoc/>
        public int Width => (int)this.desc.Width;

        /// <inheritdoc/>
        public int Height => (int)this.desc.Height;

        public static implicit operator IUnknown*(BlameTag bt) => (IUnknown*)bt.gchComObject.AddrOfPinnedObject();

        /// <summary>Gets or creates an instance of <see cref="BlameTag"/> for the given resource.</summary>
        /// <param name="trackWhat">The COM object to track.</param>
        /// <param name="source">The wrap from which a preview can acquire a live reference.</param>
        /// <param name="tracker">The tracker that owns preview maintenance.</param>
        /// <param name="isNew"><c>true</c> if the tracker is new.</param>
        /// <typeparam name="T">A COM object type.</typeparam>
        /// <returns>A new instance of <see cref="BlameTag"/>.</returns>
        public static BlameTag GetOrCreate<T>(
            T* trackWhat, IDalamudTextureWrap source, TextureTracker tracker, out bool isNew) where T : unmanaged, IUnknown.Interface
        {
            if (Get(trackWhat) is { } v)
            {
                isNew = false;
                return v;
            }

            isNew = true;
            return new((IUnknown*)trackWhat, source, tracker);
        }

        /// <summary>Gets an existing instance of <see cref="BlameTag"/> for the given resource.</summary>
        /// <param name="trackWhat">The COM object to track.</param>
        /// <typeparam name="T">A COM object type.</typeparam>
        /// <returns>An existing instance of <see cref="BlameTag"/>.</returns>
        public static BlameTag? Get<T>(T* trackWhat) where T : unmanaged, IUnknown.Interface
        {
            using var deviceChild = default(ComPtr<ID3D11DeviceChild>);
            fixed (Guid* piid = &IID.IID_ID3D11DeviceChild)
                trackWhat->QueryInterface(piid, (void**)deviceChild.GetAddressOf()).ThrowOnError();

            fixed (Guid* pMyGuid = &MyGuid)
            {
                var dataSize = (uint)nint.Size;
                IUnknown* existingTag;
                if (deviceChild.Get()->GetPrivateData(pMyGuid, &dataSize, &existingTag).SUCCEEDED)
                {
                    if (ToManagedObject(existingTag) is { } existingTagInstance)
                    {
                        existingTagInstance.Release();
                        return existingTagInstance;
                    }
                }
            }

            return null;
        }

        /// <inheritdoc/>
        public IDalamudTextureWrap? TrySharePreview()
        {
            using var scope = this.tracker.BlameTrackerLock.EnterScope();
            return this.TryRefreshPreview()
                       ? new UnknownTextureWrap((IUnknown*)this.srvDebugPreview.Get(), this.Width, this.Height, true)
                       : null;
        }

        /// <inheritdoc/>
        public void RetirePreview(long now)
        {
            if (this.srvDebugPreview.IsEmpty() || this.srvDebugPreviewExpiryTick > now)
                return;

            // A snapshot may still borrow this view when Handle creates its replacement.
            var retiredSrv = this.srvDebugPreview;
            this.srvDebugPreview.Detach();
            if (Service<InterfaceManager>.GetNullable(ExceptionPropagationMode.None) is { } im)
                im.DeferUntilFrameRetired(retiredSrv.Dispose);
            else
                retiredSrv.Dispose();
        }

        /// <inheritdoc/>
        public HRESULT QueryInterface(Guid* riid, void** ppvObject)
        {
            if (ppvObject == null)
                return E.E_POINTER;

            if (*riid == IID.IID_IUnknown ||
                *riid == MyGuid)
            {
                try
                {
                    this.AddRef();
                }
                catch
                {
                    return E.E_FAIL;
                }

                *ppvObject = (IUnknown*)this;
                return S.S_OK;
            }

            *ppvObject = null;
            return E.E_NOINTERFACE;
        }

        /// <inheritdoc/>
        public int AddRef() => IRefCountable.AlterRefCount(1, ref this.refCount, out var newRefCount) switch
        {
            IRefCountable.RefCountResult.StillAlive => newRefCount,
            IRefCountable.RefCountResult.AlreadyDisposed => throw new ObjectDisposedException(nameof(BlameTag)),
            IRefCountable.RefCountResult.FinalRelease => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException(),
        };

        /// <inheritdoc/>
        public int Release()
        {
            switch (IRefCountable.AlterRefCount(-1, ref this.refCount, out var newRefCount))
            {
                case IRefCountable.RefCountResult.StillAlive:
                    return newRefCount;

                case IRefCountable.RefCountResult.FinalRelease:
                    // The zero count signals retirement. Native release must not take the
                    // tracker lock or write the preview deadline while Handle refreshes it.
                    this.gchThis.Free();
                    this.gchComObject.Free();
                    this.gchVtbl.Free();
                    return newRefCount;

                case IRefCountable.RefCountResult.AlreadyDisposed:
                    throw new ObjectDisposedException(nameof(BlameTag));

                default:
                    throw new InvalidOperationException();
            }
        }

        /// <inheritdoc/>
        uint IUnknown.Interface.AddRef()
        {
            try
            {
                return (uint)this.AddRef();
            }
            catch
            {
                return 0;
            }
        }

        /// <inheritdoc/>
        uint IUnknown.Interface.Release()
        {
            try
            {
                return (uint)this.Release();
            }
            catch
            {
                return 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static BlameTag? ToManagedObject(void* pThis) =>
            GCHandle.FromIntPtr(((nint*)pThis)[1]).Target as BlameTag;

        private bool TryRefreshPreview()
        {
            if (this.tracker.Closed || this.IsReleased ||
                (this.srvDebugPreview.IsEmpty() && !this.TryCreatePreview()))
                return false;

            this.srvDebugPreviewExpiryTick = Environment.TickCount64 + 1000;
            return true;
        }

        private bool TryCreatePreview()
        {
            if (this.trackedView is { } tracked)
            {
                this.srvDebugPreview.Attach((ID3D11ShaderResourceView*)tracked.TryAcquire());
                return !this.srvDebugPreview.IsEmpty();
            }

            // A live tag alone cannot pin the borrowed texture against its owner's finalizer.
            if (this.source is null || !this.source.TryGetTarget(out var owner))
                return false;

            try
            {
                // Mutable wraps capture their current view under their own guard and may
                // already have changed targets since this tag was registered.
                using var retained = owner.CreateWrapSharingLowLevelResource();
                using var view = new WrapAux(retained, true);
                GC.KeepAlive(owner);
                if (Get(view.ResPtr) != this)
                    return false;

                var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC(
                    view.TexPtr,
                    D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D);
                using var srv = default(ComPtr<ID3D11ShaderResourceView>);
                if (view.DevPtr->CreateShaderResourceView(view.ResPtr, &desc, srv.GetAddressOf()).FAILED)
                    return false;

                srv.Swap(ref this.srvDebugPreview);
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }
    }
}
