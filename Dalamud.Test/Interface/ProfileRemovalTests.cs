using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Bindings.ImGui;
using Dalamud.Configuration.Internal;
using Dalamud.Game;
using Dalamud.Interface.Internal.Windows.PluginInstaller;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Profiles;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Interface;

[Collection("Native framework render synchronization")]
public class ProfileRemovalTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void DrawReturnsDuringAssignmentAndRemovalsRunInOrderBeforeOneApply()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var queued = new ManualResetEventSlim();
            var owner = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            owner.TaskQueued += queued.Set;
            using var ui = new Installer(owner);
            var first = ui.AddMembership();
            var second = ui.AddMembership();
            var id = ui.Plugin.EffectiveWorkingPluginId;
            first.SetEphemeralOverride(id, false);
            var defaultProfile = ui.Manager.DefaultProfile;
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

                using (Read<Lock>(second, "profileLock").EnterScope())
                {
                    using (Read<Lock>(defaultProfile, "profileLock").EnterScope())
                    {
                        Assert.True(ui.Click());
                        Assert.Null(ui.Request.Completion);
                        Assert.False(ui.Click());
                        Draw();
                        Assert.True(ui.Manager.IsBusy);
                        Assert.False(ui.Request.Completion!.IsCompleted);
                        Assert.False(ui.Click());
                        Draw();
                        Assert.Null(defaultProfile.WantsPlugin(id));
                        Assert.False(first.WantsPlugin(id));
                        Assert.True(second.WantsPlugin(id));
                    }

                    Assert.True(SpinWait.SpinUntil(() => first.WantsPlugin(id) == null, Timeout));
                    Assert.True(defaultProfile.WantsPlugin(id));
                    Assert.True(second.WantsPlugin(id));
                    Assert.False(queued.IsSet);
                    Draw();
                }

                Assert.True(queued.Wait(Timeout));
                Assert.Null(second.WantsPlugin(id));
                Assert.True(ui.Manager.IsBusy);
                Assert.Throws<InvalidOperationException>(() => ui.Manager.ApplyAllWantStatesAsync("other").GetAwaiter().GetResult());
                Assert.Throws<InvalidOperationException>(() => first.AddOrUpdateAsync(id, "Test", true).GetAwaiter().GetResult());
                Assert.Null(first.WantsPlugin(id));
                Draw();
                owner.Run();
                Assert.Equal(ProfileRemoval.Result.Success, ui.Finish());
                Assert.Equal(Environment.CurrentManagedThreadId, ui.Manager.ContentIdThread);
                Assert.NotEqual(ui.Manager.ContentIdThread, ui.Manager.ApplyThread);
                Assert.Equal(1, ui.Manager.Applies);
                Assert.True(ui.Refresh());
                Assert.False(ui.HasError);
            }
            finally
            {
                ImGui.DestroyContext(context);
                ImGui.SetCurrentContext(previous);
            }

            void Draw()
            {
                ImGui.NewFrame();
                ImGui.Begin("Installer");
                ui.Window.Draw();
                ImGui.End();
                ImGui.Render();
            }
        });

    [Fact]
    public void NoMatchUsesCapturedStateAndLeavesSameNameAndChangedMembershipAlone()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var profile = ui.AddMembership();
            var id = ui.Plugin.EffectiveWorkingPluginId;
            var other = Guid.NewGuid();
            Assert.True(ui.Click());
            var entry = Assert.Single(((ProfileModelV1)profile.Model).Plugins);
            entry.WorkingPluginId = other;
            ((ProfileModelV1)ui.AddMembership().Model).Plugins.Single().InternalName = "Other";
            Set(ui.Plugin, "<State>k__BackingField", PluginState.Unloaded);
            Set(ui.Plugin, "<IsBanned>k__BackingField", true);
            Assert.Equal(ProfileRemoval.Result.Success, ui.Finish());
            Assert.True(profile.WantsPlugin(other));
            Assert.True(ui.Manager.Profiles.Last().WantsPlugin(id));
            var assigned = Assert.Single(ui.Manager.DefaultProfile.Plugins);
            Assert.Equal(id, assigned.WorkingPluginId);
            Assert.Equal("Test", assigned.InternalName);
            Assert.True(assigned.IsEnabled);
            Assert.Equal(1, ui.Manager.Applies);
        });

    [Fact]
    public void HandledPluginUnloadFailureDoesNotReportASecondApplyError()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            Set(ui.Plugin, "<State>k__BackingField", PluginState.Unloaded);
            Assert.True(ui.Click());
            Set(ui.Plugin, "<State>k__BackingField", PluginState.Loaded);
            Set(ui.Plugin, "disposed", true);
            Assert.Equal(ProfileRemoval.Result.Success, ui.Finish());
            Assert.False(Assert.Single(ui.Manager.DefaultProfile.Plugins).IsEnabled);
            Assert.Equal(1, ui.Manager.Applies);
            Assert.True(ui.Refresh());
            Assert.False(ui.HasError);
        });

    [Fact]
    public void IndividualEditsReleaseTheReservationOnSuccessAndFailure()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var profile = ui.Manager.AddNewProfile();
            var id = ui.Plugin.EffectiveWorkingPluginId;
            Set(ui.Plugin, "<State>k__BackingField", PluginState.Unloaded);
            Assert.Throws<PluginNotFoundException>(() => profile.RemoveAsync(id).GetAwaiter().GetResult());
            Assert.False(ui.Manager.IsBusy);
            Assert.Equal(0, ui.Manager.Applies);
            profile.AddOrUpdateAsync(id, ui.Plugin.InternalName, false).GetAwaiter().GetResult();
            profile.SetStateAsync(true).GetAwaiter().GetResult();
            profile.RemoveAsync(id).GetAwaiter().GetResult();
            Assert.False(ui.Manager.IsBusy);
            Assert.Equal(3, ui.Manager.Applies);
            Assert.False(ui.Manager.DefaultProfile.WantsPlugin(id));
            Assert.Null(profile.WantsPlugin(id));
        });

    [Fact]
    public void ApplyWinningAfterClickRejectsRemovalBeforeAnyMutation()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var profile = ui.AddMembership();
            Assert.True(ui.Click());
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var apply = ui.Manager.ApplyAllWantStatesAsync("other", () => release.Task);
            try
            {
                ui.Request.Start();
                Assert.Equal(ProfileRemoval.Result.Busy, ui.Request.Completion!.Result);
                Assert.True(ui.Manager.IsBusy);
                Assert.Empty(ui.Manager.DefaultProfile.Plugins);
                Assert.Single(profile.Plugins);
                Assert.True(ui.Refresh());
                Assert.True(ui.HasError);
                Assert.False(ui.Click());
            }
            finally
            {
                release.SetResult();
                apply.WaitAsync(Timeout).GetAwaiter().GetResult();
            }

            Assert.False(ui.Manager.IsBusy);
            Assert.Equal(1, ui.Manager.Applies);
        });

    [Fact]
    public void FailedEditKeepsEarlierChangesAndRetryReadsCurrentMemberships()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var first = ui.AddMembership();
            var broken = (ProfileModelV1)ui.AddMembership().Model;
            var last = ui.AddMembership();
            var saved = broken.Plugins;
            broken.Plugins = null!;
            Assert.True(ui.Click());
            Assert.Equal(ProfileRemoval.Result.Partial, ui.Finish());
            Assert.Single(ui.Manager.DefaultProfile.Plugins);
            Assert.Empty(first.Plugins);
            Assert.Single(last.Plugins);
            Assert.Equal(0, ui.Manager.Applies);
            Assert.False(ui.HasError);
            broken.Plugins = saved;
            Assert.True(ui.Refresh());
            Assert.True(ui.HasError);

            var other = Guid.NewGuid();
            ((ProfileModelV1)first.Model).Plugins.Add(new() { InternalName = "Test", WorkingPluginId = other });
            Assert.True(ui.Click());
            Assert.Equal(ProfileRemoval.Result.Success, ui.Finish());
            Assert.Equal(other, Assert.Single(first.Plugins).WorkingPluginId);
            Assert.Empty(broken.Plugins);
            Assert.Empty(last.Plugins);
            Assert.Equal(1, ui.Manager.Applies);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ApplyErrorOnlyReachesTheCurrentOwner(bool dispose, bool replace)
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var queued = new ManualResetEventSlim();
            var owner = new ThreadBoundTaskScheduler(Thread.CurrentThread);
            owner.TaskQueued += queued.Set;
            using var ui = new Installer(owner);
            ui.Manager.FailApply = !replace;
            Assert.True(ui.Click());
            var request = ui.Request;
            request.Start();
            Assert.True(queued.Wait(Timeout));
            ui.Window.OnClose();
            if (dispose)
                ui.Window.Dispose();
            if (replace)
                ui.Installed[0] = CreatePlugin(request.Id);

            owner.Run();
            Assert.Equal(ProfileRemoval.Result.ApplyFailed, request.Completion!.WaitAsync(Timeout).GetAwaiter().GetResult());
            Assert.False(ui.Manager.IsBusy);
            Assert.Equal(1, ui.Manager.Applies);
            Assert.False(ui.HasError);
            if (!dispose)
                Assert.True(ui.Refresh());
            Assert.Equal(!dispose && !replace, ui.HasError);
        });

    [Fact]
    public void ReplacementDuringAnEditStopsRemainingRemovals()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var first = ui.AddMembership();
            var second = ui.AddMembership();
            var id = ui.Plugin.EffectiveWorkingPluginId;
            using (Read<Lock>(second, "profileLock").EnterScope())
            {
                Assert.True(ui.Click());
                ui.Request.Start();
                Assert.True(SpinWait.SpinUntil(() => first.WantsPlugin(id) == null, Timeout));
                Service<PluginManager>.Get().RemovePlugin(ui.Plugin);
                ui.Installed.Add(CreatePlugin(id));
            }

            Assert.Equal(ProfileRemoval.Result.Partial, ui.Finish());
            Assert.True(second.WantsPlugin(id));
            Assert.Equal(0, ui.Manager.Applies);
            Assert.True(ui.Refresh());
            Assert.False(ui.HasError);
        });

    [Fact]
    public void ProfileSortMovesOnlyTheSelectedPluginAndKeepsPinnedSearchResults()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            var selected = ui.Plugin;
            ui.AddMembership();
            var pinned = CreatePlugin(Guid.NewGuid(), "Test pinned");
            var hidden = CreatePlugin(Guid.NewGuid(), "Other");
            var unpinned = CreatePlugin(Guid.NewGuid(), "Test unpinned");
            ui.Installed.AddRange([pinned, hidden, unpinned]);
            Service<DalamudConfiguration>.Get().PinnedPluginInternalName.AddRange([selected.InternalName, pinned.InternalName]);
            const PluginInstallerWindow.PluginSortKind kind = PluginInstallerWindow.PluginSortKind.ProfileOrNot;
            Set(ui.Window, "sortKind", kind);
            Set(ui.Window, "searchText", "Test");
            var search = Read<PluginSearch>(ui.Window, "search");
            Assert.Null(search.Refresh("Test", kind, [], ui.Installed, true));
            search.Pending!.WaitAsync(Timeout).GetAwaiter().GetResult();
            Assert.NotNull(search.Refresh("Test", kind, [], ui.Installed, true));

            Assert.True(ui.Click());
            Assert.Equal(ProfileRemoval.Result.Success, ui.Finish());
            Assert.True(ui.Refresh());
            Assert.Equal(new[] { pinned, selected, hidden, unpinned }, ui.Installed);
            Assert.Equal(new[] { pinned, selected, unpinned }, Read<List<LocalPlugin>>(ui.Window, "matchingInstalled"));
        });

    [Fact]
    public void ReplacedPluginCannotStartAnEditEvenWithTheSameWorkingId()
        => SecondaryViewportPresentationTests.RunOnOwner(() =>
        {
            using var ui = new Installer();
            Assert.True(ui.Click());
            ui.Installed[0] = CreatePlugin(ui.Request.Id);
            Assert.Equal(ProfileRemoval.Result.EditFailed, ui.Finish());
            Assert.Empty(ui.Manager.DefaultProfile.Plugins);
            Assert.Equal(0, ui.Manager.Applies);
            Assert.True(ui.Refresh());
            Assert.False(ui.HasError);
        });

    private static LocalPlugin CreatePlugin(Guid id, string name = "Test")
    {
        var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
        Set(plugin, "manifest", new LocalPluginManifest { Name = name, InternalName = name, WorkingPluginId = id });
        Set(plugin, "<State>k__BackingField", PluginState.Loaded);
        return plugin;
    }

    private static T Read<T>(object target, string field) => (T)target.GetType().GetField(field, Private)!.GetValue(target)!;

    private static void Set(object target, string field, object value) => target.GetType().GetField(field, Private)!.SetValue(target, value);

    private sealed class TestManager(DalamudConfiguration config) : ProfileManager(config)
    {
        internal bool FailApply { get; set; }
        internal int Applies { get; private set; }
        internal int ApplyThread { get; private set; }
        internal int ContentIdThread { get; private set; }

        protected override ulong? FindApplicableContentIdFromGameState()
        {
            this.ContentIdThread = Environment.CurrentManagedThreadId;
            return 42;
        }

        protected override Task ApplyAllWantStatesAsync(string reason, ulong? currentCharacterContentId, ProfileRemoval? removal = null)
        {
            this.Applies++;
            this.ApplyThread = Environment.CurrentManagedThreadId;
            if (this.FailApply)
                throw new InvalidOperationException("Apply failed");

            return base.ApplyAllWantStatesAsync(reason, currentCharacterContentId, removal);
        }
    }

    private sealed class Installer : IDisposable
    {
        private readonly SceneService<DalamudConfiguration> settings;
        private readonly SceneService<PluginManager> loading = new();
        private readonly SceneService<PluginManager> plugins;
        private readonly SceneService<ProfileManager> profiles;
        private readonly SceneService<Framework> framework;

        internal Installer(TaskScheduler? scheduler = null)
        {
            var config = new DalamudConfiguration();
            this.settings = new(config);
            this.Manager = new(config);
            this.profiles = new(this.Manager);
            this.Window = new(null!, config);
            this.Installed.Add(CreatePlugin(Guid.NewGuid()));
            var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
            Set(manager, "pluginListLock", new Lock());
            Set(manager, "installedPluginsList", this.Installed);
            Set(manager, "profileManager", this.Manager);
            Set(manager, "updatablePluginsList", new List<AvailablePluginUpdate>());
            this.plugins = new(manager);
            var ticks = (Framework)RuntimeHelpers.GetUninitializedObject(typeof(Framework));
            Set(ticks, "<FrameworkThreadTaskFactory>k__BackingField", new TaskFactory(scheduler ?? TaskScheduler.Default));
            this.framework = new(ticks);
        }

        internal TestManager Manager { get; }
        internal PluginInstallerWindow Window { get; }
        internal List<LocalPlugin> Installed => Read<List<LocalPlugin>>(this.Window, "pluginListInstalled");
        internal LocalPlugin Plugin => this.Installed[0];
        internal ProfileRemoval Request => Read<ProfileRemoval>(this.Window, "profileRemoval");
        internal bool HasError => Read<bool>(this.Window, "errorModalOnNextFrame");

        public void Dispose()
        {
            this.Window.Dispose();
            this.framework.Dispose();
            this.plugins.Dispose();
            this.loading.Dispose();
            this.profiles.Dispose();
            this.settings.Dispose();
        }

        internal Profile AddMembership()
        {
            var profile = this.Manager.AddNewProfile();
            profile.Name = profile.Guid.ToString();
            ((ProfileModelV1)profile.Model).Plugins.Add(new()
            {
                InternalName = this.Plugin.InternalName,
                WorkingPluginId = this.Plugin.EffectiveWorkingPluginId,
                IsEnabled = true,
            });
            return profile;
        }

        internal bool Click() => (bool)typeof(PluginInstallerWindow).GetMethod("TryRemoveFromAllProfiles", Private)!
            .Invoke(this.Window, [this.Manager, this.Plugin])!;

        internal bool Refresh() => (bool)typeof(PluginInstallerWindow).GetMethod("RefreshProfileRemoval", Private)!
            .Invoke(this.Window, null)!;

        internal ProfileRemoval.Result Finish()
        {
            this.Request.Start();
            var result = this.Request.Completion!.WaitAsync(Timeout).GetAwaiter().GetResult();
            Assert.False(this.Manager.IsBusy);
            return result;
        }
    }
}
