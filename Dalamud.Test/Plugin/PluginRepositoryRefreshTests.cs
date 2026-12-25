using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Configuration.Internal;
using Dalamud.IoC.Internal;
using Dalamud.Networking.Http;
using Dalamud.Plugin.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Internal.Types.Manifest;
using Dalamud.Test.Interface;

using Xunit;

namespace Dalamud.Test.Plugin;

[Collection("Native framework render synchronization")]
public class PluginRepositoryRefreshTests
{
    private const string OldUrl = "fixture://repo/old";
    private const string NewUrl = "fixture://repo/new";

    [Fact]
    public async Task EditingUrlDuringThirdPartyRefreshPublishesOnlyTheNewRepository()
    {
        var requests = new RepositoryHandler();
        using var client = new HttpClient(requests);
        using var callback = new HappyEyeballsCallback();
        var http = (HappyHttpClient)RuntimeHelpers.GetUninitializedObject(typeof(HappyHttpClient));
        Set(http, "<SharedHttpClient>k__BackingField", client);
        Set(http, "<SharedHappyEyeballsCallback>k__BackingField", callback);
        using var services = new SceneService<ServiceContainer>(new ServiceContainer());
        using var network = new SceneService<HappyHttpClient>(http);

        var main = (PluginRepository)RuntimeHelpers.GetUninitializedObject(typeof(PluginRepository));
        Set(main, "<PluginMasterUrl>k__BackingField", "fixture://repo/main");
        var config = new DalamudConfiguration { ThirdRepoList = [new() { Url = OldUrl, IsEnabled = true }] };
        var manager = (PluginManager)RuntimeHelpers.GetUninitializedObject(typeof(PluginManager));
        Set(manager, "<MainRepo>k__BackingField", main);
        Set(manager, "configuration", config);
        Set(manager, "happyHttpClient", http);
        Set(manager, "pluginListLock", new Lock());
        Set(manager, "installedPluginsList", new List<LocalPlugin>());
        Set(manager, "availablePluginsList", new List<RemotePluginManifest>());
        Set(manager, "updatablePluginsList", new List<AvailablePluginUpdate>());
        using var plugins = new SceneService<PluginManager>(manager);
        var publications = new List<(string, PluginRepositoryState)>();
        manager.OnAvailablePluginsChanged += () => publications.Add((manager.Repos[1].PluginMasterUrl, manager.Repos[1].State));

        var token = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(10);
        var first = manager.SetPluginReposFromConfigAsync(true);
        var waiting = manager.WaitForReposAsync();
        var replacement = Task.CompletedTask;
        try
        {
            await requests.Started.Task.WaitAsync(timeout, token);
            config.ThirdRepoList[0].Url = NewUrl;
            replacement = manager.SetPluginReposFromConfigAsync(true);
            Assert.Same(waiting, manager.WaitForReposAsync());
            Assert.False(waiting.IsCompleted);
        }
        finally
        {
            requests.Release.TrySetResult();
            await Task.WhenAll(first, replacement, manager.WaitForReposAsync()).WaitAsync(timeout, CancellationToken.None);
        }

        Assert.Equal((NewUrl, PluginRepositoryState.Success), Assert.Single(publications));
    }

    private static void Set<T>(object target, string field, T value) =>
        target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private sealed class RepositoryHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsoluteUri == OldUrl)
            {
                this.Started.TrySetResult();
                await this.Release.Task.WaitAsync(cancellationToken);
            }

            return new HttpResponseMessage { Content = new StringContent("[]") };
        }
    }
}
