using System.Collections.Generic;
using System.IO;
using System.Linq;

using Dalamud.Utility;

namespace Dalamud.Interface.ImGuiFileDialog;

/// <summary>
/// A file or folder picker.
/// </summary>
public partial class FileDialog
{
    private readonly DriveListLoader driveListLoader = new();

    private List<FileStruct> files = [];
    private List<FileStruct> searchResults = [];

    private SortingField currentSortingField = SortingField.FileName;

    /// <summary> Fired whenever the sorting field changes. </summary>
    public event Action<SortingField>? SortOrderChanged;

    /// <summary> The sorting type of the file selector. </summary>
    public enum SortingField
    {
        /// <summary> No sorting specified. </summary>
        None = 0,

        /// <summary> Sort for ascending file names in culture-specific order. </summary>
        FileName = 1,

        /// <summary> Sort for ascending file types in culture-specific order. </summary>
        Type = 2,

        /// <summary> Sort for ascending file sizes. </summary>
        Size = 3,

        /// <summary> Sort for ascending last update dates. </summary>
        Date = 4,

        /// <summary> Sort for descending file names in culture-specific order. </summary>
        FileNameDescending = 5,

        /// <summary> Sort for descending file types in culture-specific order. </summary>
        TypeDescending = 6,

        /// <summary> Sort for descending file sizes. </summary>
        SizeDescending = 7,

        /// <summary> Sort for descending last update dates. </summary>
        DateDescending = 8,
    }

    /// <summary> The kind of entry in a directory listing. </summary>
    internal enum FileStructType
    {
        /// <summary> A regular file. </summary>
        File,

        /// <summary> A directory, including the parent entry. </summary>
        Directory,
    }

    /// <summary> Specify the current and subsequent sort order. </summary>
    /// <param name="sortingField"> The new sort order. None is invalid and will not have any effect. </param>
    public void SortFields(SortingField sortingField)
    {
        var sortFunc = GetComparison(sortingField);
        if (sortFunc is null)
            return;

        this.currentSortingField = sortingField;
        if (this.State == ScanState.Ready)
        {
            this.files.Sort(sortFunc);
            this.ApplyFilteringOnFileList();
        }

        this.SortOrderChanged?.InvokeSafely(sortingField);
    }

    private static Comparison<FileStruct>? GetComparison(SortingField sortingField)
        => sortingField switch
        {
            SortingField.FileName => SortByFileNameAsc,
            SortingField.FileNameDescending => SortByFileNameDesc,
            SortingField.Type => SortByTypeAsc,
            SortingField.TypeDescending => SortByTypeDesc,
            SortingField.Size => SortBySizeAsc,
            SortingField.SizeDescending => SortBySizeDesc,
            SortingField.Date => SortByDateAsc,
            SortingField.DateDescending => SortByDateDesc,
            _ => null,
        };

    private static int SortByFileNameDesc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.FileName[0] is '.')
        {
            if (b.FileName[0] is not '.')
            {
                return 1;
            }

            if (a.FileName.Length is 1)
            {
                return -1;
            }

            if (b.FileName.Length is 1)
            {
                return 1;
            }

            return -1 * string.Compare(a.FileName[1..], b.FileName[1..], StringComparison.CurrentCulture);
        }

        if (b.FileName[0] is '.')
        {
            return -1;
        }

        if (a.Type != b.Type)
        {
            return a.Type is FileStructType.Directory ? 1 : -1;
        }

        return -string.Compare(a.FileName, b.FileName, StringComparison.CurrentCulture);
    }

    private static int SortByFileNameAsc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.FileName[0] is '.')
        {
            if (b.FileName[0] is not '.')
            {
                return -1;
            }

            if (a.FileName.Length is 1)
            {
                return 1;
            }

            if (b.FileName.Length is 1)
            {
                return -1;
            }

            return string.Compare(a.FileName[1..], b.FileName[1..], StringComparison.CurrentCulture);
        }

        if (b.FileName[0] is '.')
        {
            return 1;
        }

        if (a.Type != b.Type)
        {
            return a.Type is FileStructType.Directory ? -1 : 1;
        }

        return string.Compare(a.FileName, b.FileName, StringComparison.CurrentCulture);
    }

    private static int SortByTypeDesc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type == FileStructType.Directory) ? 1 : -1;
        }

        return string.Compare(a.Ext, b.Ext, StringComparison.CurrentCulture);
    }

    private static int SortByTypeAsc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type == FileStructType.Directory) ? -1 : 1;
        }

        return -string.Compare(a.Ext, b.Ext, StringComparison.CurrentCulture);
    }

    private static int SortBySizeDesc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type is FileStructType.Directory) ? 1 : -1;
        }

        return a.FileSize.CompareTo(b.FileSize);
    }

    private static int SortBySizeAsc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type is FileStructType.Directory) ? -1 : 1;
        }

        return -a.FileSize.CompareTo(b.FileSize);
    }

    private static int SortByDateDesc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type == FileStructType.Directory) ? 1 : -1;
        }

        return string.Compare(a.FileModifiedDate, b.FileModifiedDate, StringComparison.CurrentCulture);
    }

    private static int SortByDateAsc(FileStruct a, FileStruct b)
    {
        switch (a.FileName, b.FileName)
        {
            case ("..", ".."): return 0;
            case ("..", _): return -1;
            case (_, ".."): return 1;
        }

        if (a.Type != b.Type)
        {
            return (a.Type == FileStructType.Directory) ? -1 : 1;
        }

        return -string.Compare(a.FileModifiedDate, b.FileModifiedDate, StringComparison.CurrentCulture);
    }

    private bool CreateDir(string dirPath)
    {
        var newPath = Path.Combine(this.currentPath, dirPath);
        if (string.IsNullOrEmpty(newPath))
        {
            return false;
        }

        Directory.CreateDirectory(newPath);
        return true;
    }

    private IEnumerable<SideBarItem> GetDrives()
    {
        return this.driveListLoader.Drives.Select(drive => new SideBarItem(drive.Name, drive.Name, FontAwesomeIcon.Server));
    }

    private void SetupSideBar()
    {
        // Redirected folders can point to an unavailable share. Validate on the scan worker.
        static string GetLocation(Environment.SpecialFolder folder)
            => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

        _ = this.driveListLoader.LoadDrivesAsync();

        var personal = Path.GetDirectoryName(GetLocation(Environment.SpecialFolder.Personal));

        this.quickAccess.Add(new SideBarItem("Desktop", GetLocation(Environment.SpecialFolder.Desktop), FontAwesomeIcon.Desktop));
        this.quickAccess.Add(new SideBarItem("Documents", GetLocation(Environment.SpecialFolder.MyDocuments), FontAwesomeIcon.File));

        if (!string.IsNullOrEmpty(personal))
        {
            this.quickAccess.Add(new SideBarItem("Downloads", Path.Combine(personal, "Downloads"), FontAwesomeIcon.Download));
        }

        this.quickAccess.Add(new SideBarItem("Favorites", GetLocation(Environment.SpecialFolder.Favorites), FontAwesomeIcon.Star));
        this.quickAccess.Add(new SideBarItem("Music", GetLocation(Environment.SpecialFolder.MyMusic), FontAwesomeIcon.Music));
        this.quickAccess.Add(new SideBarItem("Pictures", GetLocation(Environment.SpecialFolder.MyPictures), FontAwesomeIcon.Image));
        this.quickAccess.Add(new SideBarItem("Videos", GetLocation(Environment.SpecialFolder.MyVideos), FontAwesomeIcon.Video));
    }

    private SortingField GetNewSorting(int column)
        => column switch
        {
            0 when this.currentSortingField is SortingField.FileName => SortingField.FileNameDescending,
            0 => SortingField.FileName,
            1 when this.currentSortingField is SortingField.Type => SortingField.TypeDescending,
            1 => SortingField.Type,
            2 when this.currentSortingField is SortingField.Size => SortingField.SizeDescending,
            2 => SortingField.Size,
            3 when this.currentSortingField is SortingField.Date => SortingField.DateDescending,
            3 => SortingField.Date,
            _ => SortingField.None,
        };
}
