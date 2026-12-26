using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Common;
using Dalamud.Common.Game;
using Dalamud.Configuration.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Networking.Http;
using Dalamud.Plugin;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Profiles;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Test.Interface;

using Newtonsoft.Json;

using Xunit;

namespace Dalamud.Test.Plugin;

[Collection("Native framework render synchronization")]
public class PluginUpdateRollbackTests
{
    public enum Failure
    {
        BadDll,
        MissingDll,
        MissingManifest,
        LockedDll,
        ReloadFailure,
        DisabledDuringDownload,
        DestinationInUse,
        LockedMarker,
    }

    [Theory]
    [InlineData(true, Failure.BadDll)]
    [InlineData(true, Failure.ReloadFailure)]
    [InlineData(true, Failure.MissingManifest)]
    [InlineData(false, Failure.MissingManifest)]
    [InlineData(true, Failure.LockedDll)]
    [InlineData(false, Failure.MissingDll)]
    [InlineData(false, Failure.BadDll)]
    [InlineData(true, Failure.DisabledDuringDownload)]
    [InlineData(true, Failure.DestinationInUse)]
    [InlineData(false, Failure.LockedMarker)]
    public async Task FailedUpdateRestoresPreviousInstallAndAllowsRetry(bool enabled, Failure failure)
    {
        Assert.SkipUnless(failure != Failure.LockedMarker || OperatingSystem.IsWindows(), "Requires Windows file sharing semantics.");
        const string name = "RollbackFixture";
        var validManifest = failure is not (Failure.MissingManifest or Failure.DisabledDuringDownload);
        var reloadFails = failure == Failure.ReloadFailure;
        var wanted = enabled && failure != Failure.DisabledDuringDownload;
        var id = Guid.NewGuid();
        var root = Directory.CreateTempSubdirectory("dalamud-update-");
        try
        {
            using var services = new SceneService<ServiceContainer>(new ServiceContainer());
            var config = new DalamudConfiguration { PluginWaitBeforeFree = 0 };
            using var settings = new SceneService<DalamudConfiguration>(config);
            var profiles = new TestProfiles(config);
            using var profileService = new SceneService<ProfileManager>(profiles);
            var host = (global::Dalamud.Dalamud)RuntimeHelpers.GetUninitializedObject(typeof(global::Dalamud.Dalamud));
            Set(host, "<StartInfo>k__BackingField", new DalamudStartInfo { GameVersion = GameVersion.Any });
            using var hostService = new SceneService<global::Dalamud.Dalamud>(host);

            var repo = (PluginRepository)RuntimeHelpers.GetUninitializedObject(typeof(PluginRepository));
            var remote = new RemotePluginManifest
            {
                Name = name,
                InternalName = name,
                AssemblyVersion = new Version(2, 0),
                DalamudApiLevel = PluginManager.DalamudApiLevel,
                DownloadLinkInstall = "fixture://plugin/update",
                SourceRepo = repo,
                LoadRequiredState = 2,
            };
            var download = new Download { Payload = CreateArchive(remote, failure == Failure.MissingDll ? null : [1, 2, 3], validManifest) };
            using var client = new HttpClient(download);
            var http = (HappyHttpClient)RuntimeHelpers.GetUninitializedObject(typeof(HappyHttpClient));
            Set(http, "<SharedHttpClient>k__BackingField", client);
            var installed = new List<LocalPlugin>();
            var updates = new List<AvailablePluginUpdate>();
            var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
            Set(manager, "configuration", config);
            Set(manager, "profileManager", profiles);
            Set(manager, "happyHttpClient", http);
            Set(manager, "pluginDirectory", root);
            Set(manager, "pluginListLock", new Lock());
            Set(manager, "updatesInProgress", new Dictionary<Guid, TaskCompletionSource<PluginUpdateStatus>>());
            var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Set(manager, "installingDirectories", destinations);
            Set(manager, "installedPluginsList", installed);
            Set(manager, "availablePluginsList", new List<RemotePluginManifest> { remote });
            Set(manager, "updatablePluginsList", updates);
            Set(manager, "bannedPlugins", Array.Empty<BannedPlugin>());
            Set(manager, "<Repos>k__BackingField", new List<PluginRepository> { repo });
            using var plugins = new SceneService<PluginManager>(manager);

            var old = new LocalPluginManifest
            {
                InternalName = name,
                Name = name,
                WorkingPluginId = id,
                AssemblyVersion = new Version(1, 0),
                DalamudApiLevel = PluginManager.DalamudApiLevel,
            };
            var dll = LocalPluginManifest.GetPluginFile(root.CreateSubdirectory(Path.Combine(name, "1.0")), old);
            var pluginBytes = BuildPlugin(name);
            if (failure == Failure.LockedMarker)
                download.Payload = CreateArchive(remote, pluginBytes, true);

            var otherTarget = Path.Combine(root.FullName, name, "2.0");
            if (failure == Failure.DestinationInUse)
            {
                destinations.Add(otherTarget);
                Directory.CreateDirectory(otherTarget);
                File.WriteAllText(Path.Combine(otherTarget, "in-progress"), "Other install");
            }

            File.WriteAllBytes(dll.FullName, pluginBytes);
            old.Save(LocalPluginManifest.GetManifestFile(dll), "test");
            var previous = new PreviousPlugin(dll, old, enabled, reloadFails);
            installed.Add(previous);
            await profiles.DefaultProfile.AddOrUpdateAsync(id, name, enabled, apply: false);
            var update = new AvailablePluginUpdate(previous, remote, false);
            updates.Add(update);
            LocalPlugin? candidate = null;
            FileStream? lockedFile = null;
            var protectedPrevious = false;
            manager.OnInstalledPluginsChanged += CaptureCandidate;

            void CaptureCandidate()
            {
                candidate = manager.InstalledPlugins.FirstOrDefault(x => x.EffectiveVersion == remote.AssemblyVersion);
                if (candidate == null) return;
                manager.OnInstalledPluginsChanged -= CaptureCandidate;
                protectedPrevious = destinations.Contains(dll.DirectoryName!);
                if (failure == Failure.LockedDll)
                    lockedFile = File.OpenRead(candidate.DllFile.FullName);
                if (failure == Failure.LockedMarker)
                {
                    // Simulate a plugin that completed activation before the marker can be removed.
                    lockedFile = File.OpenRead(candidate.DllFile.DirectoryName + ".broken");
                    typeof(LocalPlugin).GetProperty(nameof(LocalPlugin.State))!.SetValue(candidate, PluginState.Loaded);
                }
            }

            var token = TestContext.Current.CancellationToken;
            var timeout = TimeSpan.FromSeconds(10);
            var pending = manager.UpdateSinglePluginAsync(update, notify: false, dryRun: false);
            Task<PluginUpdateStatus> duplicate;
            try
            {
                await download.Started.Task.WaitAsync(timeout, token);
                duplicate = manager.UpdateSinglePluginAsync(update, notify: false, dryRun: false);
                Assert.False(duplicate.IsCompleted);
                Assert.Same(previous, Assert.Single(manager.InstalledPlugins));
                Assert.Equal(enabled, previous.IsLoaded);
                if (failure == Failure.DisabledDuringDownload)
                    await profiles.DefaultProfile.AddOrUpdateAsync(id, name, false, apply: false);
            }
            finally
            {
                download.Release.TrySetResult();
            }

            PluginUpdateStatus result;
            try
            {
                result = await pending.WaitAsync(timeout, token);
                Assert.Same(result, await duplicate.WaitAsync(timeout, token));
            }
            finally
            {
                lockedFile?.Dispose();
            }

            Assert.Equal(PluginUpdateStatus.StatusKind.FailedLoad, result.Status);
            if (validManifest && failure is not (Failure.MissingDll or Failure.DestinationInUse))
            {
                // Enabled plugins use the real loader. Disabled plugins only check assembly metadata.
                Assert.NotNull(candidate);
                Assert.Equal(enabled ? PluginState.LoadError : PluginState.Unloaded, candidate.State);
                Assert.Throws<ObjectDisposedException>(() => candidate.CheckPolicy());
                Assert.True(protectedPrevious);
            }
            else
            {
                Assert.Null(candidate);
            }

            Assert.Same(previous, Assert.Single(manager.InstalledPlugins));
            Assert.True(previous.CheckPolicy());
            Assert.Equal(wanted ? 1 : 0, previous.LoadAttempts);
            Assert.Equal(reloadFails ? PluginState.LoadError : wanted ? PluginState.Loaded : PluginState.Unloaded, previous.State);
            Assert.Equal(wanted, profiles.DefaultProfile.WantsPlugin(id));
            if (failure == Failure.LockedDll && OperatingSystem.IsWindows())
            {
                var marker = Path.Combine(root.FullName, name, "2.0.broken");
                Assert.True(File.Exists(marker));
                Assert.False(File.Exists(Path.Combine(root.FullName, name, ".broken")));
                manager.CleanupPlugins();
                Assert.False(File.Exists(marker));
            }

            Assert.Equal(pluginBytes, File.ReadAllBytes(dll.FullName));
            if (failure == Failure.DestinationInUse)
            {
                Assert.Equal("Other install", File.ReadAllText(Path.Combine(otherTarget, "in-progress")));
                Assert.True(destinations.Remove(otherTarget));
            }
            else
            {
                Assert.False(Directory.Exists(otherTarget));
            }

            var retry = Assert.Single(manager.UpdatablePlugins);
            Assert.Same(previous, retry.InstalledPlugin);

            // A disabled plugin should update without constructing its game-facing UI services.
            await profiles.DefaultProfile.AddOrUpdateAsync(id, name, false, apply: false);
            download.Payload = CreateArchive(remote, pluginBytes, true);
            var retried = await manager.UpdateSinglePluginAsync(retry, notify: true, dryRun: false).WaitAsync(timeout, token);
            Assert.Equal(PluginUpdateStatus.StatusKind.Success, retried.Status);
            var current = Assert.Single(manager.InstalledPlugins);
            Assert.Equal(remote.AssemblyVersion, current.EffectiveVersion);
            Assert.Equal(id, current.EffectiveWorkingPluginId);
            Assert.Equal(PluginState.Unloaded, current.State);
            Assert.Equal(pluginBytes, File.ReadAllBytes(current.DllFile.FullName));
            Assert.False(File.Exists(current.DllFile.DirectoryName + ".broken"));
            Assert.Throws<ObjectDisposedException>(() => previous.CheckPolicy());
            Assert.Empty(manager.UpdatablePlugins);
            Assert.Empty(destinations);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupPreservesLastWorkingVersionAfterInterruptedUpdate(bool marked)
    {
        var root = Directory.CreateTempSubdirectory("dalamud-update-");
        try
        {
            var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
            Set(manager, "pluginDirectory", root);
            var previous = root.CreateSubdirectory(Path.Combine("Test", "1.0"));
            var candidate = root.CreateSubdirectory(Path.Combine("Test", "2.0"));
            File.WriteAllText(Path.Combine(previous.FullName, "Test.dll"), "Previous");
            File.WriteAllText(Path.Combine(previous.FullName, "Test.json"), "{}");
            File.WriteAllText(Path.Combine(candidate.FullName, "Test.json"), "{}");
            if (marked)
            {
                File.WriteAllText(candidate.FullName + ".broken", string.Empty);
                File.WriteAllText(Path.Combine(candidate.FullName, "Test.dll"), "Partially copied");
            }

            manager.CleanupPlugins();
            Assert.Equal("Previous", File.ReadAllText(Path.Combine(previous.FullName, "Test.dll")));
            Assert.False(Directory.Exists(candidate.FullName));
            Assert.False(File.Exists(candidate.FullName + ".broken"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void Set<T>(object target, string field, T value) =>
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static byte[] BuildPlugin(string name)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule(name).DefineType(name, TypeAttributes.Public, typeof(object), [typeof(IDalamudPlugin)]);
        type.DefineDefaultConstructor(MethodAttributes.Public);
        type.DefineMethod(nameof(IDisposable.Dispose), MethodAttributes.Public | MethodAttributes.Virtual, typeof(void), Type.EmptyTypes)
            .GetILGenerator().Emit(OpCodes.Ret);
        type.CreateType();
        using var stream = new MemoryStream();
        assembly.Save(stream);
        return stream.ToArray();
    }

    private static byte[] CreateArchive(RemotePluginManifest manifest, byte[]? bytes, bool includeManifest)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (bytes != null)
            {
                using var dll = archive.CreateEntry(manifest.InternalName + ".dll").Open();
                dll.Write(bytes);
            }

            if (includeManifest)
            {
                using var writer = new StreamWriter(archive.CreateEntry(manifest.InternalName + ".json").Open());
                writer.Write(JsonConvert.SerializeObject(manifest));
            }
        }

        return stream.ToArray();
    }

    private sealed class PreviousPlugin : LocalPlugin
    {
        private readonly bool fail;

        internal PreviousPlugin(FileInfo dll, LocalPluginManifest manifest, bool enabled, bool fail)
            : base(dll, manifest)
        {
            this.State = enabled ? PluginState.Loaded : PluginState.Unloaded;
            this.fail = fail;
        }

        internal int LoadAttempts { get; private set; }

        public override Task LoadAsync(PluginLoadReason reason, bool reloading = false, CancellationToken cancellationToken = default)
        {
            this.LoadAttempts++;
            this.State = this.fail ? PluginState.LoadError : PluginState.Loaded;
            return this.fail ? Task.FromException(new InvalidOperationException("Rollback reload failed")) : Task.CompletedTask;
        }
    }

    private sealed class TestProfiles(DalamudConfiguration config) : ProfileManager(config)
    {
        protected override ulong? FindApplicableContentIdFromGameState() => null;
    }

    private sealed class Download : HttpMessageHandler
    {
        internal required byte[] Payload { get; set; }
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            this.Started.TrySetResult();
            await this.Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage { Content = new ByteArrayContent(this.Payload) };
        }
    }
}
