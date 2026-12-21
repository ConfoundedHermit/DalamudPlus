using System.IO;
using System.Linq;
using System.Threading;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.ImGuiBackend;
using Dalamud.Interface.Style;
using Dalamud.Interface.Utility;
using Dalamud.Utility.Timing;

using TerraFX.Interop.DirectX;

using static TerraFX.Interop.Windows.Windows;

using ERROR = TerraFX.Interop.Windows.ERROR;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace Dalamud.Interface.Internal;

/// <summary>Configures and publishes the scene as one recoverable initialization attempt.</summary>
internal partial class InterfaceManager
{
    private bool backendInitializationFailed;
    private int? viewportClassCollisionGeneration;
    private (Type Type, string Message)? lastConfigurationFailure;

    private unsafe Dx11Win32Backend InitBackend(
        IDXGISwapChain* swapChain, ID3D11Texture2D* gameTexture, int generation)
    {
        Dx11Win32Backend? candidate = null;
        string forwarderIdentity;
        var subscribed = false;
        var configuring = false;
        try
        {
            using (Timings.Start("IM Scene Init"))
            {
                var protection = this.RequestProtectionForChain((nint)swapChain);
                candidate = new Dx11Win32Backend(swapChain, protection, gameTexture, this.getGameTarget);
                this.viewportClassCollisionGeneration = null;
                var kernel = KernelDevice.StaticAddressPointers.ppInstance == null ? null : KernelDevice.Instance();
                forwarderIdentity = candidate.CompareForwarderIdentity(kernel == null ? 0 : (nint)kernel->D3D11Forwarder);
                this.assertHandler.Setup();
                configuring = true;
                this.ConfigureBackend(candidate);
                configuring = false;
                this.lastConfigurationFailure = null;
                candidate.BuildUi += this.Display;
                candidate.NewInputFrame += this.OnNewInputFrame;
                candidate.NewRenderFrame += this.UpdateGameViewportFlags;
                candidate.PostCopy += this.PostImGuiCopy;
                candidate.RenderingTerminated += this.OnRenderingTerminated;
                candidate.RendererDeviceLost += this.OnRendererDeviceLost;
                candidate.TargetIncompatible += this.OnTargetIncompatible;
                candidate.FrameInterrupted += this.OnFrameInterrupted;
            }

            var scene = Service<InterfaceManagerWithScene>.GetAsync();
            // Only the final validation and publication need to exclude resize and shutdown.
            // Both can win while construction, native registration or configuration is in progress.
            using (this.gameTargetLock.EnterScope())
            using (this.hookCleanupLock.EnterScope())
            {
                if (!this.CanPublishGameBackend(swapChain, gameTexture, generation))
                    throw new OperationCanceledException("The interface stopped or the game presentation target changed during initialization.");

                this.wndProcHookManager.PreWndProc += this.WndProcHookManagerOnPreWndProc;
                subscribed = true;
                var previousViewport = ImGuiHelpers.MainViewport;
                ImGuiHelpers.MainViewport = ImGui.GetMainViewport();
                this.backend = candidate;
                try
                {
                    // Scene continuations may run immediately after Provide. Nothing may fall back to
                    // rollback after this point, even if a later Step or Render fails.
                    Service<InterfaceManagerWithScene>.Provide(new(this));
                }
                catch
                {
                    Interlocked.CompareExchange(ref this.backend, null, candidate);
                    ImGuiHelpers.MainViewport = previousViewport;
                    this.backendInitializationFailed = scene.IsCompleted;
                    throw;
                }
            }
        }
        catch (Exception error)
        {
            if (candidate is not null)
            {
                if (subscribed)
                    this.wndProcHookManager.PreWndProc -= this.WndProcHookManagerOnPreWndProc;

                candidate.BuildUi -= this.Display;
                candidate.NewInputFrame -= this.OnNewInputFrame;
                candidate.NewRenderFrame -= this.UpdateGameViewportFlags;
                candidate.PostCopy -= this.PostImGuiCopy;
                candidate.RenderingTerminated -= this.OnRenderingTerminated;
                candidate.RendererDeviceLost -= this.OnRendererDeviceLost;
                candidate.TargetIncompatible -= this.OnTargetIncompatible;
                candidate.FrameInterrupted -= this.OnFrameInterrupted;

                // Dispose synchronously on the thread that created the native window and contexts.
                Cleanup(this.assertHandler.Shutdown);
                Cleanup(candidate.DisposeUnpublished);
            }

            // Retry a transient configuration error once. Rebuilding the entire scene every
            // Present cannot repair a persistent error such as a missing saved style color.
            var repeated = false;
            if (configuring && error is not OperationCanceledException && this.IsGameFrameCurrent(generation))
            {
                var failure = (error.GetType(), error.Message);
                repeated = this.lastConfigurationFailure == failure;
                this.lastConfigurationFailure = failure;
            }
            else if (candidate == null && error.HResult == (int)HRESULT_FROM_WIN32(ERROR.ERROR_CLASS_ALREADY_EXISTS) &&
                     this.IsGameFrameCurrent(generation))
            {
                // Only bound a repeated viewport class collision. Other target acquisition errors can be transient.
                repeated = this.viewportClassCollisionGeneration == generation;
                this.viewportClassCollisionGeneration = generation;
            }

            // Native type initializer and binding failures cannot be retried in this process.
            if (repeated || error is TypeInitializationException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                this.backendInitializationFailed = true;
                Cleanup(() => Service<InterfaceManagerWithScene>.ProvideException(error));
            }

            throw;
        }

        // The game backend takes its device directly from the texture and verifies view creation on it.
        Log.Information(
            "[IM] Scene & ImGui setup OK! Renderer and game texture owner {Owner:l}, renderer and kernel D3D11 forwarder COM identity {Identity:l}.",
            "same", forwarderIdentity);
        return candidate;

        static void Cleanup(Action action)
        {
            try
            {
                action();
            }
            catch (Exception cleanupError)
            {
                Log.Error(cleanupError, "Error rolling back interface initialization");
            }
        }
    }

    private unsafe void ConfigureBackend(Dx11Win32Backend newBackend)
    {
        var startInfo = Service<Dalamud>.Get().StartInfo;
        var configuration = Service<DalamudConfiguration>.Get();

        var iniFileInfo = new FileInfo(
            Path.Combine(Path.GetDirectoryName(startInfo.ConfigurationPath)!, "dalamudUI.ini"));

        try
        {
            if (iniFileInfo.Length > 1200000)
            {
                Log.Warning("dalamudUI.ini was over 1mb, deleting");
                iniFileInfo.CopyTo(
                    Path.Combine(
                        iniFileInfo.DirectoryName!,
                        $"dalamudUI-{DateTimeOffset.Now.ToUnixTimeSeconds()}.ini"));
                iniFileInfo.Delete();
            }
        }
        catch (FileNotFoundException)
        {
            Log.Warning("dalamudUI.ini did not exist, ImGUI will create a new one.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not delete dalamudUI.ini");
        }

        newBackend.UpdateCursor = this.isOverrideGameCursor;
        newBackend.IniPath = iniFileInfo.FullName;

        StyleModel.TransferOldModels();

        StyleModelV1[] builtInStyles = [StyleModelV1.DalamudStandard, StyleModelV1.DalamudClassic, StyleModelV1.DalamudHazy];

        if (configuration.SavedStyles == null ||
            configuration.SavedStyles.All(x => x.Name != builtInStyles[0].Name))
        {
            configuration.SavedStyles = [.. builtInStyles];
            configuration.ChosenStyle = builtInStyles[0].Name;
        }

        // Keep built-in styles at the start of the saved list.
        for (var i = 0; i < builtInStyles.Length; i++)
        {
            if (configuration.SavedStyles.Count <= i || configuration.SavedStyles[i].Name != builtInStyles[i].Name)
                configuration.SavedStyles.Insert(i, builtInStyles[i]);
            else
                configuration.SavedStyles[i] = builtInStyles[i];
        }

        // Fall back to the standard style if the saved selection no longer exists.
        var style = configuration.SavedStyles.FirstOrDefault(x => x.Name == configuration.ChosenStyle);
        if (style == null)
        {
            style = StyleModelV1.DalamudStandard;
            configuration.ChosenStyle = style.Name;
            configuration.QueueSave();
        }

        style.Apply();

        ImGui.GetIO().FontGlobalScale = configuration.GlobalUiScale;

        if (!configuration.IsDocking)
        {
            ImGui.GetIO().ConfigFlags &= ~ImGuiConfigFlags.DockingEnable;
        }
        else
        {
            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        }

        // Apply the configured gamepad capabilities.
        if (!configuration.IsGamepadNavigationEnabled)
        {
            ImGui.GetIO().BackendFlags &= ~ImGuiBackendFlags.HasGamepad;
            ImGui.GetIO().ConfigFlags &= ~ImGuiConfigFlags.NavEnableSetMousePos;
        }
        else
        {
            ImGui.GetIO().BackendFlags |= ImGuiBackendFlags.HasGamepad;
            ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.NavEnableSetMousePos;
        }

        // Start with gamepad navigation inactive.
        ImGui.GetIO().ConfigFlags &= ~ImGuiConfigFlags.NavEnableGamepad;
    }
}
