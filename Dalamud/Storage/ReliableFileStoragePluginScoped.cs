using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.IoC;
using Dalamud.IoC.Internal;
using Dalamud.Plugin.Internal.Types;
using Dalamud.Plugin.Services;

namespace Dalamud.Storage;

#pragma warning disable Dalamud001

/// <summary>
/// Plugin-scoped VFS wrapper.
/// </summary>
[PluginInterface]
[ServiceManager.ScopedService]
#pragma warning disable SA1015
[ResolveVia<IReliableFileStorage>]
#pragma warning restore SA1015
public class ReliableFileStoragePluginScoped : IReliableFileStorage, IInternalDisposableService, IInternalAsyncDisposableService
{
    private readonly Guid containerId;
    private readonly PendingStorageOperations pending;
    private readonly TaskFactory workers;

    [ServiceManager.ServiceDependency]
    private readonly ReliableFileStorage storage;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReliableFileStoragePluginScoped"/> class.
    /// </summary>
    /// <param name="plugin">The owner plugin.</param>
    [ServiceManager.ServiceConstructor]
    internal ReliableFileStoragePluginScoped(LocalPlugin plugin)
        : this(Service<ReliableFileStorage>.Get(), plugin.EffectiveWorkingPluginId)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ReliableFileStoragePluginScoped"/> class.</summary>
    /// <param name="storage">Shared file storage.</param>
    /// <param name="containerId">Backup container for this plugin instance.</param>
    /// <param name="scheduler">Optional worker scheduler for controlled dispatch.</param>
    internal ReliableFileStoragePluginScoped(ReliableFileStorage storage, Guid containerId, TaskScheduler? scheduler = null)
    {
        this.storage = storage;
        this.containerId = containerId;
        this.pending = new(nameof(ReliableFileStoragePluginScoped), storage.Pending);
        this.workers = new(CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskContinuationOptions.None, scheduler ?? TaskScheduler.Default);
    }

    /// <inheritdoc/>
    public long MaxFileSizeBytes => 64 * 1024 * 1024;

    /// <inheritdoc/>
    public bool Exists(string path)
    {
        this.pending.ThrowIfClosed();
        return this.storage.Exists(path, this.containerId);
    }

    /// <inheritdoc/>
    public Task WriteAllTextAsync(string path, string? contents)
    {
        // Route through WriteAllBytesAsync so all write tracking and size checks are centralized.
        ArgumentException.ThrowIfNullOrEmpty(path);

        var bytes = Encoding.UTF8.GetBytes(contents ?? string.Empty);
        return this.WriteAllBytesAsync(path, bytes);
    }

    /// <inheritdoc/>
    public Task WriteAllTextAsync(string path, string? contents, Encoding encoding)
    {
        // Route through WriteAllBytesAsync so all write tracking and size checks are centralized.
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(encoding);

        var bytes = encoding.GetBytes(contents ?? string.Empty);
        return this.WriteAllBytesAsync(path, bytes);
    }

    /// <inheritdoc/>
    public Task WriteAllBytesAsync(string path, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(bytes);

        if (bytes.LongLength > this.MaxFileSizeBytes)
            throw new ArgumentException($"The provided data exceeds the maximum allowed size of {this.MaxFileSizeBytes} bytes.", nameof(bytes));

        return this.Dispatch(async () =>
        {
            await this.storage.WriteAllBytesAsync(path, bytes, this.containerId).ConfigureAwait(false);
            return true;
        });
    }

    /// <inheritdoc/>
    public Task<string> ReadAllTextAsync(string path, bool forceBackup = false)
        => this.ReadAllTextAsync(path, Encoding.UTF8, forceBackup);

    /// <inheritdoc/>
    public Task<string> ReadAllTextAsync(string path, Encoding encoding, bool forceBackup = false)
    {
        this.pending.ThrowIfClosed();
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(encoding);

        return this.ReadAsync<string>(path, forceBackup, encoding.GetString);
    }

    /// <inheritdoc/>
    public Task ReadAllTextAsync(string path, Action<string> reader)
    {
        this.pending.ThrowIfClosed();
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(reader);

        return this.storage.ReadAllTextAsync(path, reader, this.containerId);
    }

    /// <inheritdoc/>
    public Task ReadAllTextAsync(string path, Encoding encoding, Action<string> reader)
    {
        this.pending.ThrowIfClosed();
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(encoding);
        ArgumentNullException.ThrowIfNull(reader);

        return this.storage.ReadAllTextAsync(path, encoding, reader, this.containerId);
    }

    /// <inheritdoc/>
    public Task<byte[]> ReadAllBytesAsync(string path, bool forceBackup = false)
    {
        this.pending.ThrowIfClosed();
        ArgumentException.ThrowIfNullOrEmpty(path);

        return this.ReadAsync(path, forceBackup, static bytes => bytes);
    }

    /// <inheritdoc/>
    public void DisposeService() => this.pending.CloseAsync().GetAwaiter().GetResult();

    /// <inheritdoc/>
    Task IInternalAsyncDisposableService.DisposeServiceAsync() => this.pending.CloseAsync();

    /// <summary>Captures the working directory used to resolve a deferred disk read.</summary>
    /// <param name="path">The path supplied by the caller.</param>
    /// <returns>The applicable directory, or null for a fully qualified path.</returns>
    internal static string? GetReadBaseDirectory(string path)
    {
        if (Path.IsPathFullyQualified(path))
            return null;

        // A drive-relative path such as D:file can have its own working directory.
        return path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0])
                   ? Path.GetFullPath(path[..2])
                   : Environment.CurrentDirectory;
    }

    private Task<T> ReadAsync<T>(string path, bool forceBackup, Func<byte[], T> decode)
    {
        var baseDirectory = forceBackup ? null : GetReadBaseDirectory(path);
        return this.Dispatch(
            async () => decode(await this.storage.ReadAllBytesAsync(path, forceBackup, this.containerId, baseDirectory).ConfigureAwait(false)),
            this.storage.ReadSlots);
    }

    private Task<T> Dispatch<T>(Func<Task<T>> work, SemaphoreSlim? slots = null)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.pending.Register();
        _ = RunAsync();
        return result.Task;

        async Task RunAsync()
        {
            try
            {
                if (slots != null)
                    await slots.WaitAsync().ConfigureAwait(false);

                T value;
                try
                {
                    value = await this.workers.StartNew(work).Unwrap().ConfigureAwait(false);
                }
                finally
                {
                    slots?.Release();
                }

                result.SetResult(value);
            }
            catch (OperationCanceledException ex)
            {
                result.SetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                result.SetException(ex);
                _ = result.Task.Exception; // Observe even if the plugin unloads without awaiting its task.
            }
            finally
            {
                this.pending.Complete();
            }
        }
    }
}
