using System.Runtime.InteropServices;

using Dalamud.Game;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Hooking;
using Dalamud.Hooking.Internal;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Internal.ReShadeHandling;
using Dalamud.Interface.Internal.Unwrapper;
using Dalamud.Utility;

using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

using static TerraFX.Interop.Windows.Windows;

using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace Dalamud.Interface.Internal;

/// <summary>Draws on the game back buffer when the display chain may involve NvPresent.</summary>
internal partial class InterfaceManager
{
    private GamePresentation? gamePresentation;
    private GamePresentationBindings? gameBindings;
    private Hook<GamePresentDelegate>? gamePresentHook;
    private Hook<GameResizeDelegate>? gameResizeHook;
    private nint inspectedChain;
    private bool protectGameDevice;
    private bool retriedInitialGameView;
    private bool gameDrawFailed;

    // Windows x64 game entry points. Present returns void, resize reports success in AL.
    private delegate void GamePresentDelegate(nint kernel);

    private delegate byte GameResizeDelegate(nint kernel);

    private static unsafe SwapChainInspection? InspectForNvPresent(IDXGISwapChain* chain)
    {
        // Loading the DLL alone does not establish participation. Avoid changing hook selection
        // or requiring game-specific signatures for ordinary installations.
        fixed (char* module = "NvPresent64.dll")
        {
            if (GetModuleHandleW(module) == 0)
                return null;
        }

        var reShade = ReShadeAddonInterface.AllReShadeModules;
        return SwapChainInspection.Inspect(chain, reShade.Length == 1 ? reShade[0].BaseAddress : 0);
    }

    private unsafe void SetupGamePresentation(SwapChainInspection inspection)
    {
        var bindings = this.gameBindings = GamePresentationBindings.Resolve(Service<TargetSigScanner>.Get());
        this.inspectedChain = (nint)SwapChainHelper.GameDeviceSwapChain;
        this.protectGameDevice = inspection.RequestProtection;
        this.gameReShadeMode = this.dalamudConfiguration.ReShadeHandlingMode;
        this.SelectLateReShade(inspection);
        this.gamePresentation = new GamePresentation(() =>
        {
            this.gamePresentHook?.Dispose();
            this.gameResizeHook?.Dispose();
        });

        // A worker can enter either detour during setup. Publish both disabled hooks before enabling either one.
        var assembly = typeof(InterfaceManager).Assembly;
        this.gameResizeHook = new SafetyHookHook<GameResizeDelegate>(bindings.Resize, this.GameResizeDetour, assembly, deferBackup: true);
        this.gamePresentHook = new SafetyHookHook<GamePresentDelegate>(bindings.Present, this.GamePresentDetour, assembly, deferBackup: true);
        this.gameResizeHook.Enable();
        this.gamePresentHook.Enable();
        Log.Information("Drawing on the game texture. NvPresent participation {Participation}.", inspection.NvPresent);
    }

    private unsafe ComPtr<ID3D11Texture2D> AcquireGameTexture()
    {
        if (!this.gamePresentation!.ValidFrame)
            return default;

        var device = KernelDevice.Instance();
        var kernel = device == null ? null : device->SwapChain;
        if (kernel == null || (nint)kernel->DXGISwapChain != this.inspectedChain || kernel->BackBuffer == null)
            return default;

        return new((ID3D11Texture2D*)kernel->BackBuffer->D3D11Texture2D);
    }

    private void GamePresentDetour(nint kernel)
    {
        using var call = this.gamePresentation!.Enter(resize: false);
        if (!call.Tracked)
        {
            Marshal.GetDelegateForFunctionPointer<GamePresentDelegate>(this.gameBindings!.Present)(kernel);
            return;
        }

        if (call.Admitted)
        {
            try
            {
                this.DrawGameFrame(kernel);
            }
            catch (Exception ex)
            {
                this.lateReShade?.Admission.Invalidate();
                if (!this.gameDrawFailed)
                    Log.Error(ex, "Failed to draw the game frame");
                this.gameDrawFailed = true;

                if (this.backend == null && this.gamePresentation.ValidFrame)
                {
                    // Never leave scene-dependent services waiting for a permanently invalid renderer.
                    try
                    {
                        if (!Service<InterfaceManagerWithScene>.GetAsync().IsCompleted)
                            Service<InterfaceManagerWithScene>.ProvideException(ex);
                        this.ClearHooks();
                    }
                    catch (Exception cleanupError)
                    {
                        Log.Error(cleanupError, "Failed to clean up game presentation after initialization failed");
                    }
                }
            }
        }

        // No device locks or back-buffer references may cross the native call. Only its outer
        // synchronous ReShade callbacks can consume the prepared main viewport.
        ReShadeLateBridge.PresentDepth++;
        try
        {
            this.gamePresentHook!.Original(kernel);
        }
        finally
        {
            ReShadeLateBridge.PresentDepth--;
            if (call.Admitted)
                this.FinishLateReShade();
        }
    }

    private unsafe void DrawGameFrame(nint kernel)
    {
        Dx11Win32Backend? backend;
        // Pin the game objects only for setup. Drop the references before calling any plugin Draw handlers.
        using (this.gamePresentation!.TargetLock.EnterScope())
        using (var chain = this.AcquireGameChain(kernel))
        {
            if (chain.IsEmpty())
                return;

            backend = this.PrepareGameBackend(chain.Get());
        }

        if (backend == null)
        {
            if (!this.gamePresentation.ValidFrame || this.backend is not Dx11Win32Backend previous || !this.dalamudAtlas!.HasBuiltAtlas)
                return;

            // Keep servicing the existing device's queues without letting invisible UI consume input.
            this.lateReShade?.Admission.Invalidate();
            this.SuspendGameFrame(previous);
        }

        this.RenderDalamudDraw(backend);
        if (backend != null && this.gamePresentation.ValidFrame)
            this.lateReShade?.Admission.Publish();
        this.gameDrawFailed = false;
    }

    private void SuspendGameFrame(Dx11Win32Backend previous)
    {
        ResetWindowSystemInput();
        this.lastWantCapture = false;
        previous.SuspendGameFrame();
        if (Service<GamepadState>.GetNullable() is { EnableGamepadNav: true } gamepad)
            gamepad.EnableGamepadNav = false;
        this.gamepadAutoExit.Reset();
    }

    private unsafe Dx11Win32Backend? PrepareGameBackend(IDXGISwapChain* chain)
    {
        if (!this.gameBindings!.HasFullFramePresent())
        {
            if (this.backend == null)
                throw new InvalidOperationException("The game's Present routine changed before scene setup.");

            return null;
        }

        if ((nint)chain != this.inspectedChain)
        {
            using var inspection = InspectForNvPresent(chain);
            this.protectGameDevice = inspection?.RequestProtection == true;
            this.inspectedChain = (nint)chain;
            this.SelectLateReShade(inspection);
        }

        using var texture = this.AcquireGameTexture();
        if (texture.IsEmpty())
            return null;

        if (this.GetReadyBackend(chain, texture.Get(), this.protectGameDevice) is not Dx11Win32Backend backend ||
            !backend.PrepareGameFrame(chain, texture.Get(), this.protectGameDevice))
            return null;

        this.lateReShade?.BeginFrame(chain, texture.Get());
        return backend;
    }

    private unsafe ComPtr<IDXGISwapChain> AcquireGameChain(nint kernel)
    {
        if (!this.gamePresentation!.ValidFrame)
            return default;

        var device = KernelDevice.Instance();
        return kernel != 0 && device != null && (nint)device->SwapChain == kernel
                   ? new((IDXGISwapChain*)device->SwapChain->DXGISwapChain)
                   : default;
    }

    private unsafe byte GameResizeDetour(nint kernel)
    {
        using var call = this.gamePresentation!.Enter(resize: true);
        if (!call.Tracked)
            return Marshal.GetDelegateForFunctionPointer<GameResizeDelegate>(this.gameBindings!.Resize)(kernel);

        if (call.Admitted && kernel != 0)
        {
            var device = KernelDevice.Instance();
            if (device != null && (nint)device->SwapChain == kernel)
            {
                this.lateReShade?.OnResize();
                this.ResizeBuffers?.InvokeSafely();
            }
        }

        // Direct draws never retain the back buffer. The next Present samples whatever survived resize.
        return this.gameResizeHook!.Original(kernel);
    }
}
