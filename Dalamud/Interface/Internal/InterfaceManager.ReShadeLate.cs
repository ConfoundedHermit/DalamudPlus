using System.Threading;

using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;

using TerraFX.Interop.DirectX;

namespace Dalamud.Interface.Internal;

/// <summary>Uses the synchronous after-effects event only while it matches the game's live frame.</summary>
internal partial class InterfaceManager
{
    private ReShadeHandlingMode gameReShadeMode;
    private LateReShade? lateReShade;
    private Dx11Win32Backend? pendingGameFrame;

    /// <summary>Gets a value indicating whether game hooks own presentation for this session.</summary>
    internal bool UsesGamePresentation => this.gamePresentation != null;

    /// <summary>Gets a value indicating whether the frame is qualified for ReShade's after-effects event.</summary>
    internal bool DrawingAfterReShade => this.lateReShade?.Admission.IsActive == true;

    private void SelectLateReShade(SwapChainInspection? inspection)
    {
        Interlocked.Exchange(ref this.lateReShade, null)?.Dispose();
        if (inspection?.LateTarget(this.inspectedChain, this.gameReShadeMode) is not { } target)
            return;

        var methods = inspection.GameMethods;
        var admission = new ReShadeEventAdmission();
        var bridge = ReShadeLateBridge.TryAttach(target.Module, this.inspectedChain, methods.Present, methods.ResizeBuffers, admission, this.DrawAfterReShade);
        if (bridge == null)
        {
            Log.Information("ReShade has no matching startup registration. Drawing before effects.");
            return;
        }

        this.lateReShade = new(bridge, admission, methods, target.NativeChain);
        Log.Information("Checking ReShade after-effects delivery while drawing directly.");
    }

    private unsafe void DrawAfterReShade()
    {
        var route = this.lateReShade;
        var backend = this.pendingGameFrame;
        if (route == null || backend == null || !this.gamePresentation!.ValidFrame ||
            !this.gameBindings!.HasFullFramePresent() || !route.Methods.StillMatches(backend.SwapChain))
            return;

        this.IsMainThreadInPresent = true;
        try
        {
            if (backend.DrawPendingGameFrame(route.Admission))
                this.RunAfterRenderQueue();
        }
        catch (Exception ex)
        {
            route.Admission.EndFrame(drawFailed: true);
            this.SuspendGameFrame(backend);
            this.RunAfterRenderQueue();
            Log.Error(ex, "Failed to draw after ReShade. Returning to direct drawing.");
        }
        finally
        {
            this.IsMainThreadInPresent = false;
        }
    }

    private void FinishLateReShade()
    {
        var pending = this.pendingGameFrame;
        this.pendingGameFrame = null;
        try
        {
            this.lateReShade?.Admission.EndFrame();
            if (pending == null)
                return;

            // A missed delivery cannot be replayed after Present. Retire this frame and draw the next one directly.
            try
            {
                pending.DiscardPendingGameFrame();
            }
            finally
            {
                this.DisposeFrameResources();
            }
        }
        catch (Exception ex)
        {
            this.lateReShade?.Admission.Invalidate();
            Log.Error(ex, "Failed to finish ReShade presentation");
        }
    }

    private sealed class LateReShade(
        ReShadeLateBridge bridge, ReShadeEventAdmission admission, SwapChainMethods methods, nint nativeChain) : IDisposable
    {
        private readonly Guid marker = Guid.NewGuid();
        private int generation;
        private int markedGeneration = -1;
        private nint markedTexture;
        private bool hasMarker;

        public ReShadeEventAdmission Admission { get; } = admission;

        public SwapChainMethods Methods { get; } = methods;

        public void Dispose() => bridge.Dispose();

        public void OnResize()
        {
            this.Admission.Invalidate();
            Interlocked.Increment(ref this.generation);
        }

        public unsafe void BeginFrame(IDXGISwapChain* chain, ID3D11Texture2D* texture)
        {
            if (!this.Methods.StillMatches(chain))
            {
                this.Admission.Invalidate();
                return;
            }

            var current = Volatile.Read(ref this.generation);
            if (this.markedGeneration != current || this.markedTexture != (nint)texture)
            {
                // A failed resize can return the original buffer, and a new one can reuse its address.
                // Mark the resource itself without keeping a reference across resize.
                var key = this.marker;
                uint size = sizeof(uint);
                uint value = 1;
                var replaced = this.hasMarker && texture->GetPrivateData(&key, &size, &value) == DXGI.DXGI_ERROR_NOT_FOUND;
                this.hasMarker = texture->SetPrivateData(&key, sizeof(uint), &value).SUCCEEDED;
                this.Admission.Invalidate(replaced && this.hasMarker);
                this.markedTexture = (nint)texture;
                this.markedGeneration = current;
            }

            this.Admission.BeginFrame(nativeChain, current);
        }
    }
}
