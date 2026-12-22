using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Dalamud.Interface.ImGuiFileDialog;

/// <summary>
/// A file or folder picker.
/// </summary>
public partial class FileDialog
{
    private List<FilterStruct> filters = [];
    private FilterStruct selectedFilter;

    /// <summary>Selects a file filter and refreshes the listing if the filter changed.</summary>
    /// <param name="index">The zero-based index in the filter list.</param>
    internal void SetFilter(int index)
    {
        var filter = this.filters[index];
        if (filter.CollectionFilters == this.selectedFilter.CollectionFilters)
            return;

        this.selectedFilter = filter;
        this.ClearSelection();
        this.RequestListing();
    }

    [GeneratedRegex(@"[^,{}]+(\{([^{}]*?)\})?", RegexOptions.Compiled)]
    private static partial Regex FilterRegex();

    private void ParseFilters(string filters)
    {
        // ".*,.cpp,.h,.hpp"
        // "Source files{.cpp,.h,.hpp},Image files{.png,.gif,.jpg,.jpeg},.md"

        this.filters.Clear();
        if (filters.Length == 0) return;

        var currentFilterFound = false;
        var matches = FilterRegex().Matches(filters);
        foreach (Match m in matches)
        {
            var match = m.Value;
            var filter = default(FilterStruct);

            if (match.Contains('{'))
            {
                var exts = m.Groups[2].Value;
                filter = new FilterStruct
                {
                    Filter = match.Split('{')[0],
                    CollectionFilters = new HashSet<string>(exts.Split(',')),
                };
            }
            else
            {
                filter = new FilterStruct
                {
                    Filter = match,
                    CollectionFilters = [],
                };
            }

            this.filters.Add(filter);

            if (!currentFilterFound && filter.Filter == this.selectedFilter.Filter)
            {
                currentFilterFound = true;
                this.selectedFilter = filter;
            }
        }

        if (!currentFilterFound && !(this.filters.Count == 0))
        {
            this.selectedFilter = this.filters[0];
        }
    }

    private void SetSelectedFilterWithExt(string ext)
    {
        if (this.filters.Count == 0) return;
        if (string.IsNullOrEmpty(ext)) return;

        foreach (var filter in this.filters)
        {
            if (filter.FilterExists(ext))
            {
                this.selectedFilter = filter;
            }
        }

        if (this.selectedFilter.Empty())
        {
            this.selectedFilter = this.filters[0];
        }
    }

    private void ApplyFilteringOnFileList()
    {
        this.searchResults.Clear();
        if (string.IsNullOrEmpty(this.searchBuffer))
            return;

        foreach (var file in this.files)
        {
            if (file.FileName.Contains(this.searchBuffer, StringComparison.InvariantCultureIgnoreCase))
                this.searchResults.Add(file);
        }
    }
}
