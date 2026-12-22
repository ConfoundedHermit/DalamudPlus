using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace Dalamud.Test.Interface;

/// <summary>
/// Exercises presentation admission with a minimal swap chain and controlled backend failures.
/// </summary>
/// <remarks>
/// Callers must use the native framework render synchronization collection.
/// </remarks>
internal sealed class PresentationTestFixture : IDisposable
{
    public const int InitializationError = unchecked((int)0x887A0001);

    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Func<InterfaceManager, nint, uint, InterfaceManager.DisplayHooks, FrameTimingOutcome> Draw = CreateDraw();
    private readonly nint vtable;
    private readonly nint swapChain;
    private readonly nint foreignSwapChain;
    private readonly GetDescCallback getDesc;
    private readonly GetDeviceCallback getDevice;
    private readonly ReferenceCallback addRef;
    private readonly ReferenceCallback release;
    private readonly QueryInterfaceCallback queryInterface;
    private readonly Lazy<InterfaceManager.DisplayHooks> route;
    private readonly ReaderWriterLockSlim? snapshotLock;
    private readonly BackendConstructionTests.NativeComObject? texture;
    private readonly BackendConstructionTests.NativeComObject? device;
    private int references = 1;
    private int descriptorCalls;
    private int getDeviceCalls;
    private int constructorCalls;

    /// <summary>
    /// Creates a presentation target without starting game services or submitting graphics work.
    /// </summary>
    /// <param name="initialized">Supply a game backend awaiting its first snapshot.</param>
    /// <param name="manager">An optional manager whose callback state the fixture reuses.</param>
    /// <param name="gameSetup">Offer a game texture whose device fails render-target view creation.</param>
    public PresentationTestFixture(bool initialized = false, InterfaceManager? manager = null, bool gameSetup = false)
    {
        // Supply only the manager state used by admission and queued presentation work.
        this.Manager = manager ?? (InterfaceManager)RuntimeHelpers.GetUninitializedObject(typeof(InterfaceManager));
        GC.SuppressFinalize(this.Manager);
        this.SetField("renderDalamudLock", this.RenderLock);
        this.SetField("runBeforeImGuiRender", this.BeforeRender);
        this.SetField("runAfterImGuiRender", new ConcurrentQueue<Action>());
        var atlas = DispatchProxy.Create<IFontAtlas, ReadyAtlasProxy>();
        this.Atlas = (ReadyAtlasProxy)atlas;
        this.SetField("dalamudAtlas", atlas);

        // An unrelated swap chain can use the same vtable and output window as the main chain.
        this.vtable = Marshal.AllocHGlobal(18 * nint.Size);
        for (var i = 0; i < 18; i++)
            Marshal.WriteIntPtr(this.vtable, i * nint.Size, 0);
        this.swapChain = Marshal.AllocHGlobal(nint.Size);
        Marshal.WriteIntPtr(this.swapChain, this.vtable);
        this.foreignSwapChain = Marshal.AllocHGlobal(nint.Size);
        Marshal.WriteIntPtr(this.foreignSwapChain, this.vtable);
        this.getDesc = (_, desc) =>
        {
            Interlocked.Increment(ref this.descriptorCalls);
            Marshal.StructureToPtr(new DXGI_SWAP_CHAIN_DESC { OutputWindow = (HWND)42 }, desc, false);
            return 0;
        };
        this.getDevice = (nint _, nint _, out nint device) =>
        {
            device = 0;
            Interlocked.Increment(ref this.getDeviceCalls);
            return InitializationError;
        };
        this.addRef = _ => (uint)Interlocked.Increment(ref this.references);
        this.release = _ => (uint)Interlocked.Decrement(ref this.references);
        this.queryInterface = (nint _, nint _, out nint value) =>
        {
            value = 0;
            return unchecked((int)0x80004002);
        };
        this.SetSlot(0, this.queryInterface);
        this.SetSlot(1, this.addRef);
        this.SetSlot(2, this.release);
        this.SetSlot(7, this.getDevice);
        this.SetSlot(12, this.getDesc);
        this.route = new(() => InterfaceShutdownTests.ShutdownFixture.CreateDisplayRoute(this.Manager, this.swapChain));
        if (gameSetup)
        {
            this.texture = new(11);
            this.device = new(10);
            this.texture.SetCallback(10, new TextureDescriptionCallback((nint _, out D3D11_TEXTURE2D_DESC desc) =>
                desc = new()
                {
                    Width = 160, Height = 100, MipLevels = 1, ArraySize = 1, SampleDesc = new(1, 0),
                    Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                    BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET,
                }));
            this.texture.SetCallback(3, new TextureDeviceCallback((nint _, out nint device) => device = this.device.Acquire()));
            this.device.SetCallback(9, new CreateViewCallback(this.FailViewCreation));
            this.SetField("gameSetupStarted", true);
            this.SetField("gameAcquisitionLock", new Lock());
        }

        Func<(nint, nint, nint)> target = () => (1, this.swapChain, this.texture?.Address ?? 1);
        this.SetField("getGameTarget", target);
        if (gameSetup || initialized)
            this.SetField<Func<bool>>("hasFullFramePresent", () => true);

        if (initialized)
        {
            var type = typeof(Dx11Win32Backend);
            var backend = (Dx11Win32Backend)RuntimeHelpers.GetUninitializedObject(type);
            GC.SuppressFinalize(backend);
            this.snapshotLock = new();
            type.GetField("drawDataLock", PrivateInstance)!.SetValue(backend, this.snapshotLock);
            type.GetField("getGameTarget", PrivateInstance)!.SetValue(backend, target);
            type.GetField("gameTextureId", PrivateInstance)!.SetValue(backend, target().Item3);
            SecondaryViewportPresentationTests.PointerWriter(type, "swapChain")(backend, this.swapChain);
            this.SetField("backend", backend);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDescCallback(nint self, nint description);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDeviceCallback(nint self, nint iid, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void TextureDescriptionCallback(nint self, out D3D11_TEXTURE2D_DESC desc);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void TextureDeviceCallback(nint self, out nint device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateViewCallback(nint self, nint resource, nint description, out nint view);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReferenceCallback(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceCallback(nint self, nint iid, out nint value);

    public InterfaceManager Manager { get; }

    public ReadyAtlasProxy Atlas { get; }

    public Lock RenderLock { get; } = new();

    public ConcurrentQueue<Action> BeforeRender { get; } = new();

    public Action? DuringConstruction { get; set; }

    public ExceptionDispatchInfo? CallbackFailure { get; private set; }

    public int DescriptorCalls => Volatile.Read(ref this.descriptorCalls);

    public int GetDeviceCalls => Volatile.Read(ref this.getDeviceCalls);

    public int ConstructorCalls => Volatile.Read(ref this.constructorCalls);

    public int ReferenceCount => Volatile.Read(ref this.references);

    public int TextureReferences => this.texture!.ReferenceCount;

    public int DeviceReferences => this.device!.ReferenceCount;

    public nint SwapChain => this.swapChain;

    public nint ForeignSwapChain => this.foreignSwapChain;

    public FrameTimingOutcome Present(uint flags = 0) => Draw(this.Manager, this.swapChain, flags, this.route.Value);

    public void PresentForeignTarget() => Draw(this.Manager, this.foreignSwapChain, 0, this.route.Value);

    internal static void Drain(ConcurrentQueue<Action> queue)
    {
        while (queue.TryDequeue(out var action))
            action();
    }

    public void Dispose()
    {
        this.snapshotLock?.Dispose();
        this.texture?.Dispose();
        this.device?.Dispose();
        Marshal.FreeHGlobal(this.swapChain);
        Marshal.FreeHGlobal(this.foreignSwapChain);
        Marshal.FreeHGlobal(this.vtable);
        // The unmanaged vtable does not root its callback delegates.
        GC.KeepAlive(this.getDesc);
        GC.KeepAlive(this.getDevice);
        GC.KeepAlive(this.addRef);
        GC.KeepAlive(this.release);
        GC.KeepAlive(this.queryInterface);
    }

    private int FailViewCreation(nint self, nint resource, nint description, out nint view)
    {
        view = 0;
        Interlocked.Increment(ref this.constructorCalls);
        try
        {
            this.DuringConstruction?.Invoke();
        }
        catch (Exception exception)
        {
            // Capture assertions for rethrow after returning across the COM boundary.
            this.CallbackFailure = ExceptionDispatchInfo.Capture(exception);
        }

        return InitializationError;
    }

    private static Func<InterfaceManager, nint, uint, InterfaceManager.DisplayHooks, FrameTimingOutcome> CreateDraw()
    {
        // Bridge the native chain pointer and supply the same route as a DXGI callback.
        var method = new DynamicMethod(
            "PresentTestSwapChain", typeof(FrameTimingOutcome),
            [typeof(InterfaceManager), typeof(nint), typeof(uint), typeof(InterfaceManager.DisplayHooks)],
            typeof(PresentationTestFixture), true);
        var il = method.GetILGenerator();
        var timing = il.DeclareLocal(typeof(FrameTimingProbe));
        var target = il.DeclareLocal(typeof(FrameTimingTarget));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, timing);
        il.Emit(OpCodes.Ldloca, target);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, typeof(InterfaceManager).GetMethod("RenderTimedDalamudDraw", PrivateInstance)!);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Func<InterfaceManager, nint, uint, InterfaceManager.DisplayHooks, FrameTimingOutcome>>();
    }

    private void SetField<T>(string name, T value) =>
        typeof(InterfaceManager).GetField(name, PrivateInstance)!.SetValue(this.Manager, value);

    private void SetSlot(int index, Delegate callback) =>
        Marshal.WriteIntPtr(this.vtable, index * nint.Size, Marshal.GetFunctionPointerForDelegate(callback));

    /// <summary>
    /// Supplies the atlas readiness queried before rendering.
    /// </summary>
    public class ReadyAtlasProxy : DispatchProxy
    {
        public Action? OnReadiness { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_HasBuiltAtlas" => this.IsReady(),
            "get_BuildTask" => Task.CompletedTask,
            _ => throw new NotSupportedException(targetMethod?.Name),
        };

        private bool IsReady()
        {
            this.OnReadiness?.Invoke();
            return true;
        }
    }
}
