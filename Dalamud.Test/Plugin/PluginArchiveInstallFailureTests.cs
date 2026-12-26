using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Plugin;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;

using Xunit;

namespace Dalamud.Test.Plugin;

public class PluginArchiveInstallFailureTests
{
    private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [Fact]
    public async Task MissingManifestPreservesExistingVersionAndRemovesStaging()
    {
        var installRoot = Directory.CreateTempSubdirectory("dalamud-test-");
        try
        {
            const string pluginName = "ArchiveFixture";
            const string dllName = pluginName + ".dll";
            var manifest = new RemotePluginManifest { Name = pluginName, InternalName = pluginName, AssemblyVersion = new Version(1, 0) };
            var pluginDirectory = installRoot.CreateSubdirectory(pluginName);
            var versionDirectory = pluginDirectory.CreateSubdirectory(manifest.AssemblyVersion.ToString());
            var installedDll = Path.Combine(versionDirectory.FullName, dllName);
            byte[] installedBytes = [0x11, 0x22, 0x33];
            File.WriteAllBytes(installedDll, installedBytes);

            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (var payload = new StreamWriter(archive.CreateEntry(dllName).Open()))
                payload.Write("Replacement archive payload");

            stream.Position = 0;

            // Manifest validation fails before the installer needs live game services or a loaded plugin.
            var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
            var failure = await Assert.ThrowsAsync<FileNotFoundException>(
                () => InstallArchiveAsync(installRoot, manifest, stream, plugin));

            Assert.Equal(pluginName + ".json", Path.GetFileName(failure.FileName));
            var stagingPath = Path.GetDirectoryName(failure.FileName);
            Assert.NotNull(stagingPath);
            Assert.NotEqual(versionDirectory.FullName, stagingPath, StringComparer.OrdinalIgnoreCase);
            Assert.False(Directory.Exists(stagingPath));
            Assert.Equal(installedBytes, File.ReadAllBytes(installedDll));
            Assert.False(File.Exists(Path.Combine(pluginDirectory.FullName, ".broken")));
        }
        finally
        {
            installRoot.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LoadFailureRemovesPublishedVersionAndStaging()
    {
        var installRoot = Directory.CreateTempSubdirectory("dalamud-test-");
        try
        {
            var stagingDirectory = installRoot.CreateSubdirectory("staging");

            const string pluginName = "ArchiveFixture";
            var version = new Version(1, 0);
            var manifest = new RemotePluginManifest
            {
                Name = pluginName,
                InternalName = pluginName,
                AssemblyVersion = version,
                SourceRepo = (PluginRepository)RuntimeHelpers.GetUninitializedObject(typeof(PluginRepository)),
            };
            var pluginDirectory = installRoot.CreateSubdirectory(pluginName);
            var versionDirectory = pluginDirectory.CreateSubdirectory(version.ToString());
            File.WriteAllText(Path.Combine(versionDirectory.FullName, pluginName + ".dll"), "Existing payload");

            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var payload = new StreamWriter(archive.CreateEntry(pluginName + ".dll").Open()))
                    payload.Write("Replacement payload");

                // The staged validation accepts this manifest, but the loader requires a display name.
                using var manifestWriter = new StreamWriter(archive.CreateEntry(pluginName + ".json").Open());
                manifestWriter.Write($$"""{"InternalName":"{{pluginName}}","AssemblyVersion":"{{version}}"}""");
            }

            stream.Position = 0;
            var plugin = (LocalPlugin)RuntimeHelpers.GetUninitializedObject(typeof(LocalPlugin));
            typeof(LocalPlugin).GetField("manifest", PrivateInstance)!.SetValue(
                plugin, new LocalPluginManifest { InternalName = pluginName, WorkingPluginId = Guid.NewGuid() });
            typeof(LocalPlugin).GetField("<DllFile>k__BackingField", PrivateInstance)!.SetValue(
                plugin, new FileInfo(Path.Combine(pluginDirectory.FullName, "0.9", pluginName + ".dll")));

            var failure = await Assert.ThrowsAsync<Exception>(
                () => InstallArchiveAsync(installRoot, manifest, stream, plugin, stagingDirectory));

            Assert.Equal("No internal name", failure.Message);
            Assert.False(Directory.Exists(versionDirectory.FullName));
            Assert.False(Directory.Exists(stagingDirectory.FullName));
            Assert.False(File.Exists(Path.Combine(pluginDirectory.FullName, ".broken")));
        }
        finally
        {
            installRoot.Delete(recursive: true);
        }
    }

    private static Task InstallArchiveAsync(
        DirectoryInfo installRoot, RemotePluginManifest manifest, Stream stream, LocalPlugin plugin, DirectoryInfo? stagingDirectory = null)
    {
        var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
        Set("pluginDirectory", installRoot);
        Set("pluginListLock", new Lock());
        Set("installingDirectories", new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        Set("installedPluginsList", new List<LocalPlugin> { plugin });
        var install = typeof(PluginManager).GetMethod("InstallPluginInternalAsync", PrivateInstance)!;
        return (Task)install.Invoke(manager, [manifest, false, PluginLoadReason.Update, stream, plugin, stagingDirectory])!;

        void Set<T>(string field, T value) => typeof(PluginManager).GetField(field, PrivateInstance)!.SetValue(manager, value);
    }
}
