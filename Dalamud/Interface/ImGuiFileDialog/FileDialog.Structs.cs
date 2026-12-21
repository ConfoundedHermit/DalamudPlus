using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Dalamud.Interface.ImGuiFileDialog;

/// <summary>
/// A file or folder picker.
/// </summary>
public partial class FileDialog
{
    internal struct FileStruct
    {
        public FileStructType Type;
        public string FileName;
        public string Ext;
        public long FileSize;
        public string FormattedFileSize;
        public string FileModifiedDate;
    }

    private readonly struct SideBarItem
    {
        public SideBarItem(string text, string location, FontAwesomeIcon icon)
        {
            this.Text = text;
            this.Location = location;
            this.Icon = icon;
        }

        public string Text { get; init; }

        public string Location { get; init; }

        public FontAwesomeIcon Icon { get; init; }
    }

    private struct FilterStruct
    {
        public string Filter;
        public HashSet<string> CollectionFilters;

        public void Clear()
        {
            this.Filter = string.Empty;
            this.CollectionFilters.Clear();
        }

        public bool Empty()
        {
            return string.IsNullOrEmpty(this.Filter) && (this.CollectionFilters == null || (this.CollectionFilters.Count == 0));
        }

        public bool FilterExists(string filter)
        {
            return this.Filter.Equals(filter, StringComparison.InvariantCultureIgnoreCase) || (this.CollectionFilters != null && this.CollectionFilters.Any(colFilter => colFilter.Equals(filter, StringComparison.InvariantCultureIgnoreCase)));
        }
    }

    private struct IconColorItem
    {
        public FontAwesomeIcon Icon;
        public Vector4 Color;
    }
}
