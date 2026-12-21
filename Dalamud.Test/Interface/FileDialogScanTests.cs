using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.ImGuiFileDialog;

using Xunit;

using Entry = Dalamud.Interface.ImGuiFileDialog.FileDialog.DirectoryEntry;
using Sort = Dalamud.Interface.ImGuiFileDialog.FileDialog.SortingField;
using State = Dalamud.Interface.ImGuiFileDialog.FileDialog.ScanState;

namespace Dalamud.Test.Interface;

public class FileDialogScanTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public Task OnlyLatestDestinationRunsAfterTwoBlockedReads() => OnOwner(() =>
    {
        const string a = @"\\server\share\a";
        const string b = @"\\server\share\b";
        using var first = new Gate();
        using var second = new Gate();
        var calls = new ConcurrentQueue<string>();
        var owner = Environment.CurrentManagedThreadId;
        var workers = new ConcurrentBag<int>();
        var sorts = new List<int>();
        var dialog = Create(a, (path, _, _) =>
        {
            workers.Add(Environment.CurrentManagedThreadId);
            calls.Enqueue(path);
            switch (calls.Count)
            {
                case 1:
                    first.Block();
                    return [File("stale")];
                case 2:
                    second.Block();
                    throw new IOException("Late failure");
                default:
                    return [File("current")];
            }
        });
        dialog.SortOrderChanged += _ => sorts.Add(Environment.CurrentManagedThreadId);
        Assert.Equal(State.Idle, dialog.State);
        dialog.Show();
        first.WaitForEntry();
        dialog.SetPath(b);
        second.WaitForEntry();
        for (var i = 0; i < 32; i++)
        {
            dialog.SetPath(Path.Combine(b, i.ToString()));
            dialog.UpdateListing();
        }

        dialog.SetPath(a);
        Assert.Empty(dialog.VisibleFiles);
        Assert.Equal(State.Loading, dialog.State);
        Assert.Equal(0, dialog.Reader.Slots.CurrentCount);
        second.Release();
        Await(dialog);
        first.Release();
        AwaitIdleWorkers(dialog);
        dialog.UpdateListing();
        Assert.Equal([a, b, a], calls.ToArray());
        Assert.DoesNotContain(owner, workers);
        Assert.Equal([owner], sorts);
        Assert.Equal(a, dialog.GetCurrentPath());
        Assert.Equal(["..", "current"], Names(dialog));
    });

    [Fact]
    public Task FailureLeavesTheAcceptedPathAndRetryKeepsTypedText() => OnOwner(() =>
    {
        var calls = 0;
        var sorts = 0;
        var dialog = Create(@"C:\old", (_, _, _) => Interlocked.Increment(ref calls) == 2
            ? throw new UnauthorizedAccessException("Denied")
            : [File("file.txt")], ".txt");
        dialog.SortOrderChanged += _ => sorts++;
        dialog.Show();
        Await(dialog);
        Assert.True(dialog.CanConfirm);
        dialog.SetPath(@"D:\new");
        Assert.False(dialog.CanConfirm);
        Assert.Empty(dialog.VisibleFiles);
        SetText(dialog, "fileNameBuffer", "typed.txt");
        Await(dialog, State.Failed);
        for (var i = 0; i < 10; i++)
            dialog.UpdateListing();

        Assert.Equal(2, calls);
        Assert.Equal(0, sorts);
        Assert.False(dialog.CanConfirm);
        Assert.Empty(dialog.VisibleFiles);
        Assert.Equal(@"C:\old", dialog.GetCurrentPath());
        dialog.RetryListing();
        Await(dialog);
        Assert.True(dialog.CanConfirm);
        Assert.Equal([@"D:\new\typed.txt"], dialog.GetResults());
        Assert.Equal(1, sorts);
        Assert.Equal(3, calls);
    });

    [Fact]
    public Task FilterEditUsesPendingPathAndLatestSearchAndSortReuseTheRead() => OnOwner(() =>
    {
        using var gate = new Gate();
        var calls = new ConcurrentQueue<string>();
        var sorts = new List<Sort>();
        var dialog = Create(@"C:\", (path, _, _) =>
        {
            calls.Enqueue(path);
            if (calls.Count == 3)
                gate.Block();
            return [File("red.txt"), File("red.PNG"), File("RED.jpg"), File("blue.png"), File("README"), File(".red.png"), Folder("red.dir")];
        }, ".txt,Images{.png,.jpg}", ImGuiFileDialogFlags.DontShowHiddenFiles);
        dialog.SortOrderChanged += sorts.Add;
        dialog.Show();
        Await(dialog);
        Assert.Equal(["red.dir", "README", "red.txt"], Names(dialog));
        dialog.SetPath(@"C:\images");
        AwaitIdleWorkers(dialog); // Even a completed but unconsumed result must be discarded.
        dialog.SetFilter(1);
        gate.WaitForEntry();
        dialog.SetFilter(1);
        dialog.SortFields(Sort.FileNameDescending);
        SetText(dialog, "searchBuffer", "Red");
        SetText(dialog, "fileNameBuffer", "mine.jpg");
        gate.Release();
        Await(dialog);
        Assert.Equal([@"C:\", @"C:\images", @"C:\images"], calls.ToArray());
        Assert.Equal(["red.PNG", "RED.jpg", "red.dir"], Names(dialog));
        Assert.Equal([@"C:\images\mine.jpg"], dialog.GetResults());
        Assert.Equal([Sort.FileNameDescending, Sort.FileNameDescending], sorts);
    });

    [Fact]
    public Task EmptyRootKeepsTheChosenExtensionAndNameAcrossDraws() => OnOwner(() =>
    {
        var reads = 0;
        var dialog = new FileDialog("save", "Save", ".txt,.png", @"C:\", "initial", ".png", 1, false, ImGuiFileDialogFlags.HideSideBar)
        {
            Reader = new FileDialog.DirectoryReader((_, _, _) =>
            {
                Interlocked.Increment(ref reads);
                return [];
            }),
        };
        dialog.Show();
        dialog.SortFields(Sort.Date);
        var sorts = new List<Sort>();
        dialog.SortOrderChanged += sorts.Add;
        Await(dialog);
        Assert.Equal([@"C:\initial.png"], dialog.GetResults());
        Assert.Empty(sorts);
        dialog.SetFilter(0);
        SetText(dialog, "fileNameBuffer", "edited");
        Await(dialog);
        for (var i = 0; i < 10; i++)
            dialog.UpdateListing();

        Assert.Equal([@"C:\edited.txt"], dialog.GetResults());
        Assert.Equal([Sort.Date], sorts);
        Assert.Equal(2, reads);
    });

    [Fact]
    public Task ManagerPresetsPrecedeSubscriptionAndReplacementCannotPublish() => OnOwner(() =>
    {
        using var first = new Gate();
        using var second = new Gate();
        var calls = new ConcurrentQueue<string>();
        var sorts = new List<Sort>();
        var selections = new List<string>();
        var callbacks = 0;
        var manager = new FileDialogManager
        {
            Reader = new FileDialog.DirectoryReader((path, _, _) =>
            {
                calls.Enqueue(path);
                if (calls.Count == 1)
                {
                    first.Block();
                    throw new IOException("Canceled");
                }

                if (calls.Count == 2)
                    second.Block();
                return [File("a.txt"), File("b.txt")];
            }),
            GetDefaultSortOrder = () => Sort.FileNameDescending,
            SetDefaultSortOrder = sorts.Add,
        };
        manager.SelectionChanged += (_, path) => selections.Add(path);
        manager.OpenFolderDialog("old", (_, _) => callbacks++, @"C:\");
        var old = manager.CurrentDialog!;
        first.WaitForEntry();
        manager.OpenFolderDialog("next", (_, _) => callbacks++, @"D:\");
        second.WaitForEntry();
        manager.OpenFolderDialog("queued", (_, _) => callbacks++, @"E:\");
        manager.Reset();
        manager.OpenFileDialog("new", ".txt", (_, _) => callbacks++, 1, @"F:\");
        var current = manager.CurrentDialog!;
        Assert.Equal(State.Idle, old.State);
        Assert.False(old.Draw());
        old.SortFields(Sort.Size);
        Assert.Equal(0, current.Reader.Slots.CurrentCount);
        second.Release();
        Await(current);
        first.Release();
        AwaitIdleWorkers(current);
        old.UpdateListing();
        Assert.Empty(old.VisibleFiles);
        Assert.Empty(sorts);
        Assert.Empty(selections);
        Assert.Equal(0, callbacks);
        Assert.Equal([@"C:\", @"D:\", @"F:\"], calls.ToArray());
        Assert.Equal(["b.txt", "a.txt"], Names(current));
        Assert.False(current.CanConfirm);

        Select(current, "a.txt");
        Assert.True(current.CanConfirm);
        current.SortFields(Sort.FileName);
        Assert.Equal([@"F:\a.txt"], selections);
        Assert.Equal([Sort.FileName], sorts);
        Assert.Equal(selections, current.GetResults());
        current.SetPath(@"D:\");
        Assert.False(current.CanConfirm);
        Assert.Empty(current.GetResults());
        manager.Reset();
        AwaitIdleWorkers(current);
        Assert.Equal(0, callbacks);
    });

    [Fact]
    public Task HideInvalidatesBlockedReadAndShowOnlyRequestsMissingRows() => OnOwner(() =>
    {
        using var gate = new Gate();
        var calls = 0;
        var enumeratedAfterCancellation = false;
        var dialog = Create(@"C:\", (_, _, _) => Interlocked.Increment(ref calls) == 1 ? OldEntries() : [Folder("after"), File("hidden")], "");
        dialog.Show();
        gate.WaitForEntry();
        dialog.Hide();
        Assert.False(dialog.Draw());
        dialog.Show();
        dialog.Show();
        Await(dialog);
        gate.Release();
        AwaitIdleWorkers(dialog);
        dialog.Hide();
        dialog.Show();
        dialog.UpdateListing();
        Assert.Equal(2, calls);
        Assert.False(enumeratedAfterCancellation);
        Assert.Equal(["after"], Names(dialog));

        IEnumerable<Entry> OldEntries()
        {
            gate.Block();
            yield return Folder("before");
            enumeratedAfterCancellation = true;
        }
    });

    [Theory]
    [InlineData("C:", @"C:\", false)]
    [InlineData(@"C:\folder\..", @"C:\", false)]
    [InlineData(@"\\server\share\folder\..", @"\\server\share", false)]
    [InlineData(@"\\server\share\folder", @"\\server\share\folder", true)]
    [InlineData(@".\child\..", ".", true)]
    public Task PathsRespectDriveAndShareRoots(string path, string expected, bool hasParent) => OnOwner(() =>
    {
        var dialog = Create(path, (_, _, _) => [], "");
        dialog.Show();
        Await(dialog);
        Assert.Equal(Path.GetFullPath(expected), dialog.GetCurrentPath());
        Assert.Equal(hasParent ? [".."] : Array.Empty<string>(), Names(dialog));
        Assert.True(dialog.CanConfirm);
    });

    [Theory]
    [InlineData(@"\\?\C:\")]
    [InlineData(@"\\?\UNC\server\share")]
    public Task ParentRowReturnsToExtendedPathRoot(string root) => OnOwner(() =>
    {
        var dialog = Create(root, (_, _, _) => [Folder("child")], "", ImGuiFileDialogFlags.SelectOnly);
        dialog.Show();
        Await(dialog);
        Assert.Equal(["child"], Names(dialog));
        dialog.SelectDirectory("child");
        Await(dialog);
        Assert.Equal(Path.Combine(root, "child"), dialog.GetCurrentPath());
        Assert.Equal(["..", "child"], Names(dialog));
        var selections = new List<string>();
        dialog.SelectionChanged += (_, path) => selections.Add(path);
        Select(dialog, "..");
        Assert.True(dialog.CanConfirm);
        Assert.Equal([root], selections);
        Assert.Equal([root], dialog.GetResults());
        Assert.Equal(root, dialog.GetCurrentPath());
        dialog.SelectDirectory("..");
        Await(dialog);
        Assert.Equal(root, dialog.GetCurrentPath());
        Assert.Equal(["child"], Names(dialog));
    });

    [Theory]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData("")]
    public Task InvalidPathsDoNotEnumerate(string path) => OnOwner(() =>
    {
        var calls = 0;
        var dialog = Create(path, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return [];
        });
        dialog.Show();
        Await(dialog, State.Failed);
        Assert.Equal(0, calls);
        Assert.False(dialog.CanConfirm);
    });

    [Fact]
    public void FolderReaderChecksCancellationEvenWhenEveryEntryIsAFile()
    {
        using var cancellation = new CancellationTokenSource();
        var directory = Directory.CreateTempSubdirectory();
        var file = Path.Combine(directory.FullName, "only.txt");
        try
        {
            System.IO.File.WriteAllBytes(file, [1, 2, 3]);
            var reader = FileDialog.DirectoryReader.Shared;
            var entry = Assert.Single(reader.Read(directory.FullName, false, cancellation.Token));
            Assert.Equal("only.txt", entry.Name);
            Assert.Equal(3, entry.Length);
            Assert.False(entry.IsDirectory);

            using var folders = reader.Read(directory.FullName, true, cancellation.Token).GetEnumerator();
            cancellation.Cancel();
            Assert.Throws<OperationCanceledException>(() => folders.MoveNext());
        }
        finally
        {
            System.IO.File.Delete(file);
            directory.Delete();
        }
    }

    [Fact]
    public Task WorkerUsesCapturedCultureAndNamePreorderForEqualSizes() => OnOwner(() =>
    {
        var culture = new CultureInfo("de-DE", useUserOverride: false);
        CultureInfo.CurrentCulture = culture;
        var dialog = Create(@"C:\", (_, _, _) => [File("z", 1536), File("a", 1536), File(".dot", 256), Folder("child")]);
        dialog.SortFields(Sort.Size);
        dialog.Show();
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Await(dialog);
        Assert.Equal(["child", "a", "z", ".dot"], Names(dialog));
        Assert.Equal("1,5 KB", dialog.VisibleFiles[1].FormattedFileSize);
        Assert.Equal("2026.12.21 13:14", dialog.VisibleFiles[1].FileModifiedDate);
        Assert.Equal(CultureInfo.InvariantCulture, CultureInfo.CurrentCulture);
    });

    private static Task OnOwner(Action run)
        => Task.Factory.StartNew(run, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static FileDialog Create(string path, Func<string, bool, CancellationToken, IEnumerable<Entry>> read, string filters = ".*", ImGuiFileDialogFlags flags = default)
        => new("picker", "Select", filters, path, filters.Length == 0 ? "." : "default", "", 1, false, flags | ImGuiFileDialogFlags.HideSideBar)
        {
            Reader = new FileDialog.DirectoryReader(read),
        };

    private static void Await(FileDialog dialog, State expected = State.Ready)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            dialog.UpdateListing();
            return dialog.State != State.Loading;
        }, Timeout));
        Assert.Equal(expected, dialog.State);
    }

    private static void AwaitIdleWorkers(FileDialog dialog)
        => Assert.True(SpinWait.SpinUntil(() => dialog.Reader.Slots.CurrentCount == 2, Timeout));

    private static void SetText(FileDialog dialog, string field, string text)
        => typeof(FileDialog).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(dialog, text);

    private static void Select(FileDialog dialog, string name)
        => typeof(FileDialog).GetMethod("AddFileNameInSelection", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(dialog, [name, true]);

    private static string[] Names(FileDialog dialog) => dialog.VisibleFiles.Select(row => row.FileName).ToArray();

    private static Entry File(string name, long length = 0) => new(name, false, new DateTime(2026, 12, 21, 13, 14, 15), length);

    private static Entry Folder(string name) => new(name, true, new DateTime(2026, 12, 21));

    private sealed class Gate : IDisposable
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Block()
        {
            this.entered.TrySetResult();
            this.release.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        }

        public void WaitForEntry() => this.entered.Task.WaitAsync(Timeout).GetAwaiter().GetResult();

        public void Release() => this.release.TrySetResult();

        public void Dispose() => this.Release();
    }
}
