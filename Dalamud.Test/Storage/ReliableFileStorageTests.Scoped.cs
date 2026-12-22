using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Storage;
using Dalamud.Utility;

using Xunit;

namespace Dalamud.Test.Storage;

public partial class ReliableFileStorageTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedReadReturnsWhileDiskIsBusyWithoutAnotherFrameworkTick(bool text)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Thread? worker = null;
        TaskScheduler? workerScheduler = null;
        await using var fixture = new ScopedStorage(path =>
        {
            worker = Thread.CurrentThread;
            workerScheduler = TaskScheduler.Current;
            entered.Set();
            if (!release.Wait(Limit))
                throw new TimeoutException();

            return File.ReadAllBytes(path);
        });

        var scope = fixture.CreateScope();
        File.WriteAllText(fixture.Path, TestFileContent1);
        var owner = new ThreadBoundTaskScheduler(Thread.CurrentThread);
        var token = TestContext.Current.CancellationToken;
        var call = Task.Factory.StartNew<Task>(
            () => text ? scope.ReadAllTextAsync(fixture.Path) : scope.ReadAllBytesAsync(fixture.Path),
            token,
            TaskCreationOptions.None,
            owner);
        Task read;
        try
        {
            owner.Run();
            Assert.True(call.IsCompletedSuccessfully);
            read = await call;
            Assert.True(entered.Wait(Limit, token));
            Assert.NotSame(Thread.CurrentThread, worker);
            Assert.Same(TaskScheduler.Default, workerScheduler);
            Assert.False(read.IsCompleted);

            // A disk read must not retain the database lock or block an unrelated file.
            var writer = fixture.CreateScope();
            var other = fixture.Path + ".other";
            await writer.WriteAllTextAsync(other, TestFileContent2).WaitAsync(Limit, token);
            Assert.Equal(TestFileContent2, await writer.ReadAllTextAsync(other, forceBackup: true).WaitAsync(Limit, token));
        }
        finally
        {
            release.Set();
        }

        await read.WaitAsync(Limit, token);
        if (text)
            Assert.Equal(TestFileContent1, await (Task<string>)read);
        else
            Assert.Equal(Encoding.UTF8.GetBytes(TestFileContent1), await (Task<byte[]>)read);
    }

    [Fact]
    public async Task ScopedWriteWaitsForAnOpenReaderOfTheSameFileBeforeStartingItsTransaction()
    {
        using var opened = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var fixture = new ScopedStorage(path =>
        {
            using var stream = File.OpenRead(path);
            opened.Set();
            if (!release.Wait(Limit))
                throw new TimeoutException();

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        });

        var reader = fixture.CreateScope();
        var workers = new ThreadBoundTaskScheduler();
        var writer = fixture.CreateScope(workers);
        await reader.WriteAllTextAsync(fixture.Path, TestFileContent1);
        var read = reader.ReadAllTextAsync(fixture.Path);
        var token = TestContext.Current.CancellationToken;
        Task write;
        Task pump;
        try
        {
            Assert.True(opened.Wait(Limit, token));
            var alias = Path.Combine(Path.GetDirectoryName(fixture.Path)!, ".", TestFileName);
            write = writer.WriteAllTextAsync(alias, TestFileContent2);
            pump = Task.Run(() =>
            {
                workers.BoundThread = Thread.CurrentThread;
                workers.Run();
            }, token);

            Assert.True(SpinWait.SpinUntil(
                () => pump.IsCompleted || workers.BoundThread is { } thread && (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                Limit));
            Assert.False(write.IsCompleted);
            Assert.Equal(TestFileContent1, await reader.ReadAllTextAsync(fixture.Path, forceBackup: true).WaitAsync(Limit, token));
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(pump, write).WaitAsync(Limit, token);
        Assert.Equal(TestFileContent1, await read);
        Assert.Equal(TestFileContent2, await reader.ReadAllTextAsync(fixture.Path));
    }

    [Fact]
    public async Task ScopedReadsShareCapacityAndDrainEvenWhenWaitingForASlot()
    {
        await using var fixture = new ScopedStorage();
        var workers = new ThreadBoundTaskScheduler(Thread.CurrentThread);
        var submissions = 0;
        workers.TaskQueued += () => Interlocked.Increment(ref submissions);
        var first = fixture.CreateScope(workers);
        var second = fixture.CreateScope(workers);
        var active = Enumerable.Range(0, ReliableFileStorage.MaxConcurrentReads)
                               .Select(_ => first.ReadAllBytesAsync(fixture.Path))
                               .ToArray();
        var waiting = second.ReadAllTextAsync(fixture.Path);
        var drain = Close(second);
        Assert.Equal(ReliableFileStorage.MaxConcurrentReads, submissions);
        Assert.False(drain.IsCompleted);
        Assert.False(waiting.IsCompleted);

        // Existence checks happen on the worker. The file was missing at admission.
        File.WriteAllText(fixture.Path, TestFileContent1);
        workers.Run();
        // The queued read needs the second pump before the fixture can drain.
        await Task.WhenAll(active).WaitAsync(Limit, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref submissions) == active.Length + 1, Limit));
        workers.Run();
        await drain.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.True(waiting.IsCompletedSuccessfully);
        Assert.Equal(TestFileContent1, await waiting);
        Assert.Equal(ReliableFileStorage.MaxConcurrentReads, fixture.Storage.ReadSlots.CurrentCount);
    }

    [Fact]
    public async Task ScopeAndStorageKeepAnAcceptedFallbackAliveThroughConcurrentDisposal()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        await using var fixture = new ScopedStorage(_ =>
        {
            entered.Set();
            if (!release.Wait(Limit))
                throw new TimeoutException();

            throw new IOException("Disk read failed");
        });

        var scope = fixture.CreateScope();
        var other = fixture.CreateScope();
        await scope.WriteAllTextAsync(fixture.Path, TestFileContent1);
        var read = scope.ReadAllTextAsync(fixture.Path);
        Task drain;
        Task closeStorage;
        Task synchronousDispose;
        try
        {
            Assert.True(entered.Wait(Limit, TestContext.Current.CancellationToken));
            drain = Close(scope);
            Assert.Same(drain, Close(scope));
            synchronousDispose = Task.Run(scope.DisposeService, TestContext.Current.CancellationToken);
            closeStorage = Close(fixture.Storage);
            Assert.False(drain.IsCompleted);
            Assert.False(closeStorage.IsCompleted);
            Assert.Throws<ObjectDisposedException>(() => { _ = scope.ReadAllTextAsync(fixture.Path); });
            Assert.Throws<ObjectDisposedException>(() => { _ = other.ReadAllBytesAsync(fixture.Path); });
        }
        finally
        {
            release.Set();
        }

        await Task.WhenAll(drain, synchronousDispose, closeStorage).WaitAsync(Limit, CancellationToken.None);
        Assert.True(read.IsCompletedSuccessfully);
        Assert.Equal(TestFileContent1, await read);
        Assert.Same(drain, Close(scope));
    }

    [Fact]
    public async Task ScopedWriteRegistersBeforeDispatchAndClosureRejectsNewWork()
    {
        await using var fixture = new ScopedStorage();
        var workers = new ThreadBoundTaskScheduler(Thread.CurrentThread);
        var scope = fixture.CreateScope(workers);
        Task? drain = null;
        var submissions = 0;
        workers.TaskQueued += () =>
        {
            submissions++;
            drain = Close(scope);
        };

        var write = scope.WriteAllTextAsync(fixture.Path, TestFileContent1);
        Assert.NotNull(drain);
        Assert.False(drain.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => { _ = scope.WriteAllBytesAsync(fixture.Path, [1]); });
        Assert.Throws<ObjectDisposedException>(() => { _ = scope.ReadAllBytesAsync(fixture.Path); });
        Assert.Throws<ObjectDisposedException>(() => { _ = scope.ReadAllTextAsync(fixture.Path, _ => { }); });
        Assert.Throws<ObjectDisposedException>(() => scope.Exists(fixture.Path));
        Assert.Equal(1, submissions);
        Assert.False(File.Exists(fixture.Path));

        workers.Run();
        await drain.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.True(write.IsCompletedSuccessfully);
        Assert.Equal(TestFileContent1, File.ReadAllText(fixture.Path));
        scope.DisposeService();
    }

    [Fact]
    public async Task FailedDispatchAndMissingBackupsReleaseSlotsAndSurfaceErrors()
    {
        await using var fixture = new ScopedStorage();
        var rejected = fixture.CreateScope(new RejectingScheduler());
        await Assert.ThrowsAsync<TaskSchedulerException>(() => rejected.ReadAllBytesAsync(fixture.Path));
        await Assert.ThrowsAsync<TaskSchedulerException>(() => rejected.WriteAllBytesAsync(fixture.Path, [1]));
        await Close(rejected).WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(fixture.Path));

        var scope = fixture.CreateScope();
        var missing = scope.ReadAllBytesAsync(fixture.Path);
        var forced = scope.ReadAllTextAsync(fixture.Path, forceBackup: true);
        await Close(scope).WaitAsync(Limit, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FileNotFoundException>(() => missing);
        await Assert.ThrowsAsync<FileNotFoundException>(() => forced);
        Assert.Equal(ReliableFileStorage.MaxConcurrentReads, fixture.Storage.ReadSlots.CurrentCount);
    }

    [Fact]
    public async Task ScopedRelativePathsKeepTheirOriginalBackupKey()
    {
        await using var fixture = new ScopedStorage();
        var scope = fixture.CreateScope();
        var path = Path.GetRandomFileName();
        try
        {
            await scope.WriteAllTextAsync(path, TestFileContent1);
            Assert.Equal(TestFileContent1, await scope.ReadAllTextAsync(path));
            File.Delete(path);
            Assert.Equal(TestFileContent1, await scope.ReadAllTextAsync(path));
            await Assert.ThrowsAsync<FileNotFoundException>(() => scope.ReadAllTextAsync(Path.GetFullPath(path)));
        }
        finally
        {
            File.Delete(path);
        }

        var invalid = scope.ReadAllBytesAsync(" ");
        await Assert.ThrowsAsync<FileNotFoundException>(() => invalid);
    }

    [Fact]
    public void ScopedDriveRelativeReadsUseTheDriveWorkingDirectory()
    {
        var drive = Environment.CurrentDirectory.StartsWith("C:", StringComparison.OrdinalIgnoreCase) ? "D:" : "C:";
        var relative = drive + TestFileName;
        var directory = ReliableFileStoragePluginScoped.GetReadBaseDirectory(relative);
        Assert.Equal(Path.GetFullPath(drive), directory);
        Assert.Equal(Path.GetFullPath(relative), Path.GetFullPath(relative, directory!));
    }

    [Fact]
    public async Task FailedScopedWritePreservesTheLastCommittedBackup()
    {
        await using var fixture = new ScopedStorage();
        var scope = fixture.CreateScope();
        await scope.WriteAllTextAsync(fixture.Path, TestFileContent1);
        using (File.OpenRead(fixture.Path))
        {
            await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(
                () => scope.WriteAllTextAsync(fixture.Path, TestFileContent2));
        }

        Assert.Equal(TestFileContent1, await scope.ReadAllTextAsync(fixture.Path, forceBackup: true));
        Assert.Equal(TestFileContent1, await scope.ReadAllTextAsync(fixture.Path));
    }

    [Fact]
    public async Task ScopedReadsPreserveEncodingAndSeparateBackupContainers()
    {
        await using var fixture = new ScopedStorage();
        var first = fixture.CreateScope();
        var second = fixture.CreateScope();
        var path = fixture.Path;

        await first.WriteAllTextAsync(path, TestFileContent1);
        Assert.Equal(TestFileContent1, await first.ReadAllTextAsync(path));
        await second.WriteAllTextAsync(path, TestFileContent2, Encoding.Unicode);
        Assert.Equal(TestFileContent2, await second.ReadAllTextAsync(path, Encoding.Unicode));
        Assert.Equal(Encoding.UTF8.GetBytes(TestFileContent1), await first.ReadAllBytesAsync(path, forceBackup: true));

        File.Delete(path);
        Assert.True(first.Exists(path));
        Assert.Equal(TestFileContent1, await first.ReadAllTextAsync(path));
        Assert.Equal(TestFileContent2, await second.ReadAllTextAsync(path, Encoding.Unicode, forceBackup: true));
        await Assert.ThrowsAsync<FileNotFoundException>(() => fixture.CreateScope().ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedReaderRetriesOnTheCallingThread(bool explicitEncoding)
    {
        await using var fixture = new ScopedStorage();
        var scope = fixture.CreateScope();
        var encoding = explicitEncoding ? Encoding.Unicode : Encoding.UTF8;
        await scope.WriteAllTextAsync(fixture.Path, TestFileContent1, encoding);
        File.WriteAllBytes(fixture.Path, encoding.GetBytes(TestFileContent2));

        var caller = Thread.CurrentThread;
        var calls = new List<(Thread, string)>();
        var read = explicitEncoding
                       ? scope.ReadAllTextAsync(fixture.Path, encoding, Reader)
                       : scope.ReadAllTextAsync(fixture.Path, Reader);
        Assert.True(read.IsCompletedSuccessfully);
        Assert.Equal([(caller, TestFileContent2), (caller, TestFileContent1)], calls);
        await read;

        void Reader(string value)
        {
            calls.Add((Thread.CurrentThread, value));
            if (calls.Count == 1)
                throw new InvalidDataException();
        }
    }

    [Fact]
    public async Task ScopedValidationIsSynchronousAndPrecedesDispatch()
    {
        await using var fixture = new ScopedStorage();
        var scope = fixture.CreateScope(new RejectingScheduler());
        Assert.Throws<ArgumentNullException>(() => { _ = scope.ReadAllBytesAsync(null!); });
        Assert.Throws<ArgumentException>(() => { _ = scope.ReadAllTextAsync(string.Empty); });
        Assert.Throws<ArgumentNullException>(() => { _ = scope.ReadAllTextAsync(fixture.Path, (Encoding)null!); });
        Assert.Throws<ArgumentNullException>(() => { _ = scope.ReadAllTextAsync(fixture.Path, (Action<string>)null!); });
        Assert.Throws<ArgumentNullException>(() => { _ = scope.WriteAllBytesAsync(fixture.Path, null!); });
        Assert.Throws<ArgumentException>(() => { _ = scope.WriteAllTextAsync(string.Empty, null); });
        await Close(scope);
        Assert.Throws<ObjectDisposedException>(() => { _ = scope.ReadAllBytesAsync(string.Empty); });
    }

    private static Task Close(IInternalAsyncDisposableService service) => service.DisposeServiceAsync();

    private sealed class RejectingScheduler : TaskScheduler
    {
        protected override IEnumerable<Task> GetScheduledTasks() => [];

        protected override void QueueTask(Task task) => throw new InvalidOperationException("Dispatch failed");

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
    }

    private sealed class ScopedStorage : IAsyncDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
        private readonly List<ReliableFileStoragePluginScoped> scopes = [];

        public ScopedStorage(Func<string, byte[]>? readFile = null)
        {
            this.Storage = new(this.directory.FullName, readFile);
            this.Path = System.IO.Path.Combine(this.directory.FullName, TestFileName);
        }

        public ReliableFileStorage Storage { get; }

        public string Path { get; }

        public ReliableFileStoragePluginScoped CreateScope(TaskScheduler? scheduler = null)
        {
            var scope = new ReliableFileStoragePluginScoped(this.Storage, Guid.NewGuid(), scheduler);
            this.scopes.Add(scope);
            return scope;
        }

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(this.scopes.Select(Close)).WaitAsync(Limit);
            await Close(this.Storage).WaitAsync(Limit);
            this.directory.Delete(true);
        }
    }
}
