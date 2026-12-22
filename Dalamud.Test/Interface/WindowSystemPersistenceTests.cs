using System;
using System.IO;
using System.Numerics;
using System.Reactive.Disposables;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.Windowing.Persistence;
using Dalamud.Storage;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class WindowSystemPersistenceTests
{
    private int saves;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultFirstDrawAndReopenPreservePendingWork(bool pending)
    {
        this.WithPersistence((config, persistence) =>
        {
            if (pending)
            {
                config.DutyFinderChatMessage = false;
                config.QueueSave();
            }

            var window = new TestWindow { IsOpen = true };
            var host = new WindowHost(window);
            Draw(host, persistence);
            config.Update();
            Assert.Empty(persistence.ActivePreset.Windows);
            Assert.Equal(pending ? 1 : 0, this.saves);

            window.IsOpen = false;
            Draw(host, persistence);
            window.IsOpen = true;
            Draw(host, persistence);
            config.Update();
            Assert.Equal(2, window.Opens);
            Assert.Empty(persistence.ActivePreset.Windows);
            Assert.Equal(pending ? 1 : 0, this.saves);
        });
    }

    [Fact]
    public void PinningDuringFirstOpenCreatesAPreset()
    {
        this.WithPersistence((config, persistence) =>
        {
            var window = new TestWindow { IsOpen = true, PinOnOpen = true };
            var id = Draw(new WindowHost(window), persistence);
            config.Update();
            Assert.True(persistence.GetWindow(id)!.IsPinned);
            Assert.Equal(1, this.saves);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WindowHostSavesAnInPlaceEditToTheStoredPreset(bool renameAndReset)
    {
        this.WithPersistence((config, persistence) =>
        {
            var stored = new PresetModel.PresetWindow { IsPinned = true };
            var window = new TestWindow { IsOpen = true };
            var host = new WindowHost(window);
            var id = Draw(host, persistence, stored);
            config.Update();
            Assert.True(window.IsPinned);
            Assert.Equal(0, this.saves);

            // Model the options menu marking the host dirty, then let PostHandlePreset apply the edit.
            if (renameAndReset)
            {
                window.WindowName = "Renamed preset test";
                window.IsPinned = false;
            }
            else
            {
                window.IsClickthrough = true;
            }

            typeof(WindowHost).GetField("presetDirty", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, true);
            var currentId = Draw(host, persistence);
            config.Update();
            Assert.Same(stored, persistence.GetWindow(id));
            Assert.Equal(!renameAndReset, stored.IsPinned);
            Assert.Equal(!renameAndReset, stored.IsClickThrough);
            if (renameAndReset)
                Assert.Null(persistence.GetWindow(currentId));

            Assert.Equal(1, this.saves);
        });
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, 0.5f)]
    public void ResetRemovesTheStoredPresetAndSavesOnlyOnce(bool topMost, float? blur)
    {
        this.WithPersistence((config, persistence) =>
        {
            const uint id = 42;
            persistence.ActivePreset.Windows.Add(id, new() { IsPinned = true, IsTopMost = topMost, BlurFactorOverride = blur });
            var stored = persistence.GetWindow(id)!;

            // IsDefault currently ignores both IsTopMost and BlurFactorOverride.
            stored.IsPinned = false;
            Assert.True(stored.IsDefault);
            persistence.SaveWindow(id, stored);
            config.Update();
            Assert.Null(persistence.GetWindow(id));
            Assert.Equal(1, this.saves);

            persistence.SaveWindow(id, stored);
            config.Update();
            Assert.Null(persistence.GetWindow(id));
            Assert.Equal(1, this.saves);
        });
    }

    private static uint Draw(WindowHost host, WindowSystemPersistence persistence, PresetModel.PresetWindow? stored = null)
    {
        ImGui.NewFrame();
        var id = ImGui.GetID(host.Window.WindowName);
        if (stored != null)
            persistence.ActivePreset.Windows.Add(id, stored);

        host.DrawInternal(new() { Flags = WindowHost.WindowDrawFlags.IsReducedMotion }, persistence);
        ImGui.Render();
        return id;
    }

    private void WithPersistence(Action<DalamudConfiguration, WindowSystemPersistence> test)
    {
        SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            var directory = Directory.CreateTempSubdirectory("dalamud-presets-");
            using var cleanup = Disposable.Create(() => directory.Delete(true));
            var storage = new ReliableFileStorage(directory.FullName);
            using var closeStorage = Disposable.Create(((IInternalDisposableService)storage).DisposeService);
            using var files = new SceneService<ReliableFileStorage>(storage);
            var path = Path.Combine(directory.FullName, "config.json");
            var config = DalamudConfiguration.Load(path, storage).GetAwaiter().GetResult();
            using var settings = new SceneService<DalamudConfiguration>(config);
            config.DalamudConfigurationSaved += _ => this.saves++;

            var previous = ImGui.GetCurrentContext();
            var context = ImGui.CreateContext();
            ImGui.SetCurrentContext(context);
            try
            {
                var io = ImGui.GetIO();
                Marshal.WriteIntPtr(Unsafe.As<ImGuiIOPtr, nint>(ref io), (int)Marshal.OffsetOf<ImGuiIO>("IniFilename"), nint.Zero);
                io.DisplaySize = new Vector2(800, 600);
                io.Fonts.AddFontDefault();
                io.Fonts.Build();

                using var flush = Disposable.Create(((IInternalDisposableService)config).DisposeService);
                test(config, new WindowSystemPersistence());
            }
            finally
            {
                ImGui.DestroyContext(context);
                ImGui.SetCurrentContext(previous);
            }

            Assert.Equal(this.saves > 0, File.Exists(path));
        });
    }

    private sealed class TestWindow() : Window("Preset test", ImGuiWindowFlags.NoTitleBar)
    {
        public bool PinOnOpen { get; init; }

        public int Opens { get; private set; }

        public override void OnOpen()
        {
            this.Opens++;
            if (this.PinOnOpen)
                this.IsPinned = true;
        }

        public override void Draw()
        {
        }
    }
}
