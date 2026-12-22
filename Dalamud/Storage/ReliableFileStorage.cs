using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Logging.Internal;
using Dalamud.Utility;

using SQLite;

namespace Dalamud.Storage;

/*
 * TODO: A file that is read frequently, but written very rarely, might not have offline changes by users persisted
 * into the backup database, since it is only written to the backup database when it is written to the filesystem.
 */

/// <summary>
/// A service that provides a reliable file storage.
/// Implements a VFS that writes files to the disk, and additionally keeps files in a SQLite database
/// for journaling/backup purposes.
/// Consumers can choose to receive a backup if they think that the file is corrupt.
/// </summary>
/// <remarks>
/// This is not an early-loaded service, as it is needed before they are initialized.
/// </remarks>
[ServiceManager.ProvidedService]
internal class ReliableFileStorage : IInternalDisposableService, IInternalAsyncDisposableService
{
    /// <summary>Maximum simultaneous plugin value reads across all scopes.</summary>
    internal const int MaxConcurrentReads = 4;

    private static readonly ModuleLog Log = ModuleLog.Create<ReliableFileStorage>();

    private readonly Lock syncRoot = new();
    private readonly Dictionary<string, FileGate> activeFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, byte[]> readFile;

    private SQLiteConnection? db;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReliableFileStorage"/> class.
    /// </summary>
    /// <param name="vfsDbPath">Path to the VFS.</param>
    /// <param name="readFile">Optional filesystem reader.</param>
    public ReliableFileStorage(string vfsDbPath, Func<string, byte[]>? readFile = null)
    {
        this.readFile = readFile ?? File.ReadAllBytes;
        var databasePath = Path.Combine(vfsDbPath, "dalamudVfs.db");

        Log.Verbose("Initializing VFS database at {Path}", databasePath);

        try
        {
            this.SetupDb(databasePath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load VFS database, starting fresh");

            try
            {
                if (File.Exists(databasePath))
                    File.Delete(databasePath);

                this.SetupDb(databasePath);
            }
            catch (Exception)
            {
                // ignored, we can run without one
            }
        }
    }

    /// <summary>Gets the shared limit for plugin reads. Waiters have not opened their files yet.</summary>
    internal SemaphoreSlim ReadSlots { get; } = new(MaxConcurrentReads, MaxConcurrentReads);

    /// <summary>Gets the operations retaining this storage, including scopes already unloading independently.</summary>
    internal PendingStorageOperations Pending { get; } = new(nameof(ReliableFileStorage));

    /// <summary>
    /// Check if a file exists.
    /// This will return true if the file does not exist on the filesystem, but in the transparent backup.
    /// You must then use this instance to read the file to ensure consistency.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <param name="containerId">The container to check in.</param>
    /// <returns>True if the file exists.</returns>
    public bool Exists(string path, Guid containerId = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (File.Exists(path))
            return true;

        var normalizedPath = NormalizePath(path);
        lock (this.syncRoot)
            return this.db?.Table<DbFile>().FirstOrDefault(f => f.Path == normalizedPath && f.ContainerId == containerId) != null;
    }

    /// <summary>
    /// Write all text to a file.
    /// </summary>
    /// <param name="path">Path to write to.</param>
    /// <param name="contents">The contents of the file.</param>
    /// <param name="containerId">Container to write to.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task WriteAllTextAsync(string path, string? contents, Guid containerId = default)
        => await this.WriteAllTextAsync(path, contents, Encoding.UTF8, containerId);

    /// <summary>
    /// Write all text to a file.
    /// </summary>
    /// <param name="path">Path to write to.</param>
    /// <param name="contents">The contents of the file.</param>
    /// <param name="encoding">The encoding to write with.</param>
    /// <param name="containerId">Container to write to.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task WriteAllTextAsync(string path, string? contents, Encoding encoding, Guid containerId = default)
    {
        var bytes = encoding.GetBytes(contents ?? string.Empty);
        await this.WriteAllBytesAsync(path, bytes, containerId);
    }

    /// <summary>
    /// Write all bytes to a file.
    /// </summary>
    /// <param name="path">Path to write to.</param>
    /// <param name="bytes">The contents of the file.</param>
    /// <param name="containerId">Container to write to.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public Task WriteAllBytesAsync(string path, byte[] bytes, Guid containerId = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        // MoveFileEx cannot replace a destination held open by File.ReadAllBytes on Windows.
        // Wait for readers of this file before entering the shared database transaction.
        var diskPath = Path.GetFullPath(path);
        using var access = this.EnterFile(diskPath, write: true);
        using (this.syncRoot.EnterScope())
        {
            if (this.db == null)
            {
                FilesystemUtil.WriteAllBytesSafe(diskPath, bytes);
                return Task.CompletedTask;
            }

            this.db.RunInTransaction(() =>
            {
                var normalizedPath = NormalizePath(path);
                var file = this.db.Table<DbFile>().FirstOrDefault(f => f.Path == normalizedPath && f.ContainerId == containerId);
                if (file == null)
                {
                    file = new DbFile
                    {
                        ContainerId = containerId,
                        Path = normalizedPath,
                        Data = bytes,
                    };
                    this.db.Insert(file);
                }
                else
                {
                    file.Data = bytes;
                    this.db.Update(file);
                }

                FilesystemUtil.WriteAllBytesSafe(diskPath, bytes);
            });
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Read all text from a file.
    /// If the file does not exist on the filesystem, a read is attempted from the backup. The backup is not
    /// automatically written back to disk, however.
    /// </summary>
    /// <param name="path">The path to read from.</param>
    /// <param name="forceBackup">Whether the backup of the file should take priority.</param>
    /// <param name="containerId">The container to read from.</param>
    /// <returns>All text stored in this file.</returns>
    /// <exception cref="FileNotFoundException">Thrown if the file does not exist on the filesystem or in the backup.</exception>
    public Task<string> ReadAllTextAsync(string path, bool forceBackup = false, Guid containerId = default)
        => this.ReadAllTextAsync(path, Encoding.UTF8, forceBackup, containerId);

    /// <summary>
    /// Read all text from a file.
    /// If the file does not exist on the filesystem, a read is attempted from the backup. The backup is not
    /// automatically written back to disk, however.
    /// </summary>
    /// <param name="path">The path to read from.</param>
    /// <param name="encoding">The encoding to read with.</param>
    /// <param name="forceBackup">Whether the backup of the file should take priority.</param>
    /// <param name="containerId">The container to read from.</param>
    /// <returns>All text stored in this file.</returns>
    /// <exception cref="FileNotFoundException">Thrown if the file does not exist on the filesystem or in the backup.</exception>
    public async Task<string> ReadAllTextAsync(string path, Encoding encoding, bool forceBackup = false, Guid containerId = default)
    {
        var bytes = await this.ReadAllBytesAsync(path, forceBackup, containerId);
        return encoding.GetString(bytes);
    }

    /// <summary>
    /// Read all text from a file, and automatically try again with the backup if the file does not exist or
    /// the <paramref name="reader"/> function throws an exception. If the backup read also throws an exception,
    /// or the file does not exist in the backup, a <see cref="FileReadException"/> is thrown.
    /// </summary>
    /// <param name="path">The path to read from.</param>
    /// <param name="reader">Lambda that reads the file. Throw here to automatically attempt a read from the backup.</param>
    /// <param name="containerId">The container to read from.</param>
    /// <exception cref="FileNotFoundException">Thrown if the file does not exist on the filesystem or in the backup.</exception>
    /// <exception cref="FileReadException">Thrown here if the file and the backup fail their read.</exception>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task ReadAllTextAsync(string path, Action<string> reader, Guid containerId = default)
        => await this.ReadAllTextAsync(path, Encoding.UTF8, reader, containerId);

    /// <summary>
    /// Read all text from a file, and automatically try again with the backup if the file does not exist or
    /// the <paramref name="reader"/> function throws an exception. If the backup read also throws an exception,
    /// or the file does not exist in the backup, a <see cref="FileReadException"/> is thrown.
    /// </summary>
    /// <param name="path">The path to read from.</param>
    /// <param name="encoding">The encoding to read with.</param>
    /// <param name="reader">Lambda that reads the file. Throw here to automatically attempt a read from the backup.</param>
    /// <param name="containerId">The container to read from.</param>
    /// <exception cref="FileNotFoundException">Thrown if the file does not exist on the filesystem or in the backup.</exception>
    /// <exception cref="FileReadException">Thrown here if the file and the backup fail their read.</exception>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task ReadAllTextAsync(string path, Encoding encoding, Action<string> reader, Guid containerId = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        // TODO: We are technically reading one time too many here, if the file does not exist on the FS, ReadAllText
        // fails over to the backup, and then the backup fails to read in the lambda. We should do something about that,
        // but it's not a big deal. Would be nice if ReadAllText could indicate if it did fail over.

        // 1.) Try without using the backup
        try
        {
            var text = await this.ReadAllTextAsync(path, encoding, false, containerId);
            reader(text);
            return;
        }
        catch (FileNotFoundException)
        {
            // We can't do anything about this.
            throw;
        }
        catch (Exception ex)
        {
            Log.Verbose(ex, "First chance read from {Path} failed, trying backup", path);
        }

        // 2.) Try using the backup
        try
        {
            var text = await this.ReadAllTextAsync(path, encoding, true, containerId);
            reader(text);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Second chance read from {Path} failed, giving up", path);
            throw new FileReadException(ex);
        }
    }

    /// <summary>
    /// Read all bytes from a file.
    /// If the file does not exist on the filesystem, a read is attempted from the backup. The backup is not
    /// automatically written back to disk, however.
    /// </summary>
    /// <param name="path">The path to read from.</param>
    /// <param name="forceBackup">Whether the backup of the file should take priority.</param>
    /// <param name="containerId">The container to read from.</param>
    /// <param name="baseDirectory">Working directory captured for a deferred relative path.</param>
    /// <returns>All bytes stored in this file.</returns>
    /// <exception cref="FileNotFoundException">Thrown if the file does not exist on the filesystem or in the backup.</exception>
    public async Task<byte[]> ReadAllBytesAsync(string path, bool forceBackup = false, Guid containerId = default, string? baseDirectory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        if (forceBackup)
        {
            var normalizedPath = NormalizePath(path);
            lock (this.syncRoot)
            {
                if (this.db == null)
                    throw new FileNotFoundException("Backup database was not available");

                var file = this.db.Table<DbFile>().FirstOrDefault(f => f.Path == normalizedPath && f.ContainerId == containerId)
                    ?? throw new FileNotFoundException();
                return file.Data;
            }
        }

        // Only the disk lookup uses the resolved path. Backups use the original key.
        string diskPath;
        try
        {
            diskPath = baseDirectory == null ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDirectory);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            // File.Exists treats an invalid filesystem path as missing.
            return await this.ReadAllBytesAsync(path, true, containerId);
        }

        if (!File.Exists(diskPath))
            return await this.ReadAllBytesAsync(path, true, containerId);

        try
        {
            using var access = this.EnterFile(diskPath, write: false);
            return this.readFile(diskPath);
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to read file from disk, falling back to database");
            return await this.ReadAllBytesAsync(path, true, containerId);
        }
    }

    /// <inheritdoc/>
    void IInternalDisposableService.DisposeService() => this.DisposeCoreAsync().GetAwaiter().GetResult();

    /// <inheritdoc/>
    Task IInternalAsyncDisposableService.DisposeServiceAsync() => this.DisposeCoreAsync();

    /// <summary>
    /// Replace possible non-portable parts of a path with portable versions.
    /// </summary>
    /// <param name="path">The path to normalize.</param>
    /// <returns>The normalized path.</returns>
    private static string NormalizePath(string path)
    {
        // Replace users folder
        var usersFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        path = path.Replace(usersFolder, "%USERPROFILE%");

        return path;
    }

    private FileLease EnterFile(string path, bool write)
    {
        FileGate access;
        lock (this.activeFiles)
        {
            if (!this.activeFiles.TryGetValue(path, out access!))
                this.activeFiles.Add(path, access = new());

            // Count waiters too, so the last active reader cannot remove a waiting writer's lock.
            access.Users++;
        }

        try
        {
            if (write)
                access.Gate.EnterWriteLock();
            else
                access.Gate.EnterReadLock();
            return new(this, path, access, write);
        }
        catch
        {
            this.ReleaseFile(path, access);
            throw;
        }
    }

    private void ReleaseFile(string path, FileGate access)
    {
        lock (this.activeFiles)
        {
            if (--access.Users == 0)
            {
                this.activeFiles.Remove(path);
                access.Gate.Dispose();
            }
        }
    }

    private void SetupDb(string path)
    {
        this.db = new SQLiteConnection(path,
                                       SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex);
        this.db.CreateTable<DbFile>();
    }

    private async Task DisposeCoreAsync()
    {
        await this.Pending.CloseAsync().ConfigureAwait(false);
        lock (this.syncRoot)
        {
            this.ReadSlots.Dispose();
            this.db?.Dispose();
            this.db = null;
        }
    }

    private readonly struct FileLease(ReliableFileStorage owner, string path, FileGate access, bool write) : IDisposable
    {
        public void Dispose()
        {
            if (write)
                access.Gate.ExitWriteLock();
            else
                access.Gate.ExitReadLock();
            owner.ReleaseFile(path, access);
        }
    }

    private sealed class FileGate
    {
        public ReaderWriterLockSlim Gate { get; } = new();

        public int Users { get; set; }
    }

    private class DbFile
    {
        [PrimaryKey]
        [AutoIncrement]
        public int Id { get; set; }

        public Guid ContainerId { get; set; }

        public string Path { get; set; } = null!;

        public byte[] Data { get; set; } = null!;
    }
}
