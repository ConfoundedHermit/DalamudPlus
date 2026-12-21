using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Utility;

namespace Dalamud.Interface.ImGuiFileDialog;

/// <summary>
/// A file or folder picker.
/// </summary>
public partial class FileDialog
{
    private Destination destination;
    private long lifetime;
    private long requestNumber;
    private CancellationTokenSource? scanCancellation;
    private Task<Listing>? pendingListing;
    private bool notifySortOnSuccess;
    private string? scanError;

    internal enum ScanState
    {
        Idle,
        Loading,
        Ready,
        Failed,
    }

    internal DirectoryReader Reader { get; init; } = DirectoryReader.Shared;

    internal ScanState State { get; private set; }

    internal IReadOnlyList<FileStruct> VisibleFiles => string.IsNullOrEmpty(this.searchBuffer) ? this.files : this.searchResults;

    internal string? AcceptedPath => this.pathDecomposition.Count == 0 ? null : this.currentPath;

    internal void SelectDirectory(string name) => this.SetPath(this.GetEntryPath(name));

    internal void SetPath(string path)
    {
        this.destination = new Destination(path);
        this.searchBuffer = string.Empty;
        this.selectedSideBar = string.Empty;
        this.pathInputActivated = false;
        this.pathInputBuffer = path;
        this.createDirectoryMode = false;
        this.ClearSelection();
        this.RequestListing();
    }

    internal void RetryListing() => this.RequestListing();

    // Only the owner consumes the current task. Even a completed scan is discarded on replacement.
    internal void UpdateListing()
    {
        if (!this.visible || this.pendingListing is not { IsCompletedSuccessfully: true } completed)
            return;

        var listing = completed.GetAwaiter().GetResult();
        this.pendingListing = null;
        this.scanCancellation!.Dispose();
        this.scanCancellation = null;

        var request = listing.Request;
        if (request.Lifetime != this.lifetime || request.Number != this.requestNumber)
            return;

        if (listing.Error != null)
        {
            this.scanError = listing.Error;
            this.State = ScanState.Failed;
            return;
        }

        if (request.Sort != this.currentSortingField)
        {
            // The table header changed during the read. Reuse the private rows on the worker.
            this.RequestListing(listing);
            return;
        }

        this.SetCurrentDir(listing.Path);
        this.destination = new Destination(listing.Path);
        this.files = listing.Files;
        this.ApplyFilteringOnFileList();
        this.State = ScanState.Ready;

        // The synchronous constructor used to sort before consumers could subscribe.
        if (this.notifySortOnSuccess)
            this.SortOrderChanged?.InvokeSafely(this.currentSortingField);
    }

    private static async Task<Listing> ScanAsync(DirectoryReader reader, ScanRequest request, Listing? previous, CancellationToken token)
    {
        try
        {
            await reader.Slots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(
                    () =>
                    {
                        CultureInfo.CurrentCulture = request.Culture;
                        var path = previous?.Path ?? request.Destination.Resolve();
                        var rows = previous?.Files ?? ReadRows(reader, request, path, token);
                        token.ThrowIfCancellationRequested();
                        rows.Sort(GetComparison(request.Sort)!);
                        return new Listing(request, path, rows, null);
                    }, token).ConfigureAwait(false);
            }
            finally
            {
                // Cancellation cannot interrupt a blocked filesystem call. It still owns the slot.
                reader.Slots.Release();
            }
        }
        catch (Exception ex)
        {
            return new Listing(request, request.Destination.Input, [], ex.Message);
        }
    }

    private static List<FileStruct> ReadRows(DirectoryReader reader, ScanRequest request, string path, CancellationToken token)
    {
        var rows = new List<FileStruct>();
        if (Path.GetDirectoryName(path) != null)
        {
            rows.Add(new FileStruct
            {
                Type = FileStructType.Directory,
                FileName = "..",
                Ext = string.Empty,
                FileModifiedDate = string.Empty,
                FormattedFileSize = string.Empty,
            });
        }

        // Field comparators can tie. Keep the original directory-first name order before List.Sort.
        rows.AddRange(EnumerateRows().OrderByDescending(row => row.Type).ThenBy(row => row.FileName));
        return rows;

        IEnumerable<FileStruct> EnumerateRows()
        {
            using var entries = reader.Read(path, request.DirectoriesOnly, token).GetEnumerator();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!entries.MoveNext())
                    yield break;

                var entry = entries.Current;
                if (string.IsNullOrEmpty(entry.Name) || (request.HideDotFiles && entry.Name[0] == '.'))
                    continue;

                if (!entry.IsDirectory && request.DirectoriesOnly)
                    continue;

                var extension = entry.IsDirectory ? string.Empty : Path.GetExtension(entry.Name);
                if (extension.Length != 0 && !request.Filter.Empty() && request.Filter.Filter != ".*" && !request.Filter.FilterExists(extension))
                    continue;

                yield return new FileStruct
                {
                    FileName = entry.Name,
                    Type = entry.IsDirectory ? FileStructType.Directory : FileStructType.File,
                    FileModifiedDate = FormatModifiedDate(entry.Modified),
                    FileSize = entry.Length,
                    FormattedFileSize = entry.IsDirectory ? string.Empty : BytesToString(entry.Length),
                    Ext = extension.Trim('.'),
                };
            }
        }
    }

    private void ClearSelection()
    {
        this.selectedFileNames.Clear();
        this.lastSelectedFileName = string.Empty;
        if (this.IsDirectoryMode() || this.flags.HasFlag(ImGuiFileDialogFlags.SelectOnly))
            this.SetDefaultFileName();

        this.okResultToConfirm = false;
        this.isOk = false;
        this.wantsToQuit = false;
        this.notifySortOnSuccess = true;
    }

    private void CancelListing()
    {
        if (this.scanCancellation == null)
            return;

        this.scanCancellation.Cancel();
        this.scanCancellation.Dispose();
        this.scanCancellation = null;
        this.pendingListing = null;
        this.State = ScanState.Idle;
    }

    private void RequestListing(Listing? previous = null)
    {
        this.CancelListing();
        this.files = [];
        this.searchResults = [];
        this.scanError = null;
        this.State = ScanState.Loading;

        var filter = this.selectedFilter;
        if (filter.CollectionFilters != null)
            filter.CollectionFilters = new HashSet<string>(filter.CollectionFilters, filter.CollectionFilters.Comparer);

        var request = new ScanRequest(
            this.lifetime,
            ++this.requestNumber,
            this.destination,
            this.flags.HasFlag(ImGuiFileDialogFlags.DontShowHiddenFiles),
            this.IsDirectoryMode(),
            filter,
            this.currentSortingField,
            CultureInfo.ReadOnly((CultureInfo)CultureInfo.CurrentCulture.Clone()));
        this.scanCancellation = new CancellationTokenSource();

        // A blocked share must not retain plugin state through the caller's execution context.
        using (ExecutionContext.SuppressFlow())
            this.pendingListing = ScanAsync(this.Reader, request, previous, this.scanCancellation.Token);
    }

    internal readonly record struct DirectoryEntry(string Name, bool IsDirectory, DateTime Modified, long Length = 0);

    internal sealed class DirectoryReader(Func<string, bool, CancellationToken, IEnumerable<DirectoryEntry>> read)
    {
        internal static DirectoryReader Shared { get; } = new(Enumerate);

        internal SemaphoreSlim Slots { get; } = new(2, 2);

        internal Func<string, bool, CancellationToken, IEnumerable<DirectoryEntry>> Read { get; } = read;

        private static IEnumerable<DirectoryEntry> Enumerate(string path, bool directoriesOnly, CancellationToken token)
        {
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException($"Cannot open directory '{path}'.");

            token.ThrowIfCancellationRequested();
            return new FileSystemEnumerable<DirectoryEntry>(
                path,
                static (ref FileSystemEntry entry) => new DirectoryEntry(
                    entry.FileName.ToString(), entry.IsDirectory, entry.LastWriteTimeUtc.LocalDateTime, entry.IsDirectory ? 0 : entry.Length),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
            {
                // A folder picker may skip thousands of files inside a single MoveNext.
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    token.ThrowIfCancellationRequested();
                    return !directoriesOnly || entry.IsDirectory;
                },
            };
        }
    }

    private readonly record struct Destination(string Input)
    {
        // Capture relative inputs now, including Home ("."). Full path expansion can probe short names.
        private string? BasePath { get; } = Path.IsPathFullyQualified(Input) ? null : Environment.CurrentDirectory;

        public string Resolve()
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(this.Input);
            var path = this.Input.Length == 2 && this.Input[1] == ':' ? this.Input + '\\' : this.Input;
            var full = Path.TrimEndingDirectorySeparator(this.BasePath == null ? Path.GetFullPath(path) : Path.GetFullPath(path, this.BasePath));
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
            {
                var separator = full.IndexOf('\\', 2);
                if (separator <= 2 || separator == full.Length - 1)
                    throw new DirectoryNotFoundException("Specify a network share.");
            }

            return full;
        }
    }

    private sealed record ScanRequest(
        long Lifetime,
        long Number,
        Destination Destination,
        bool HideDotFiles,
        bool DirectoriesOnly,
        FilterStruct Filter,
        SortingField Sort,
        CultureInfo Culture);

    private sealed record Listing(ScanRequest Request, string Path, List<FileStruct> Files, string? Error);
}
