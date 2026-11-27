using System;
using System.IO;
using System.IO.Compression;

using Dalamud.Plugin.Internal;

using Xunit;

namespace Dalamud.Test.Plugin;

public class PluginArchiveExtractionTests : IDisposable
{
    private readonly DirectoryInfo stagingDirectory = Directory.CreateTempSubdirectory("dalamud-test-");

    [Fact]
    public void ExtractsNestedFilesEmptyEntriesAndOverwritesDuplicates()
    {
        using var archive = OpenArchive(
            ("assets/data/info.txt", "old"),
            ("assets/data/info.txt", "new"),
            ("assets/empty/", null),
            ("assets/zero.bin", null));

        PluginManager.ExtractPluginArchive(archive, this.stagingDirectory);

        var root = this.stagingDirectory.FullName;
        Assert.Equal("new", File.ReadAllText(Path.Combine(root, "assets", "data", "info.txt")));
        Assert.True(Directory.Exists(Path.Combine(root, "assets", "empty")));
        Assert.Equal(0L, new FileInfo(Path.Combine(root, "assets", "zero.bin")).Length);
    }

    [Fact]
    public void ExtractsTildeFilenameThroughDifferentlyCasedStagingPath()
    {
        var staging = this.stagingDirectory.CreateSubdirectory("MixTemp");
        var alias = new DirectoryInfo(Path.Combine(this.stagingDirectory.FullName, "mixtemp"));
        Assert.SkipUnless(alias.Exists, "The fixture requires a case-insensitive filesystem.");
        using var archive = OpenArchive(("plain.txt", "plain"), ("assets/notes~1.txt", "tilde"));

        PluginManager.ExtractPluginArchive(archive, alias);

        Assert.Equal("plain", File.ReadAllText(Path.Combine(staging.FullName, "plain.txt")));
        Assert.Equal("tilde", File.ReadAllText(Path.Combine(staging.FullName, "assets", "notes~1.txt")));
    }

    [Theory]
    [InlineData("./")]
    [InlineData("././")]
    [InlineData("./././")]
    [InlineData(".//./")]
    [InlineData("././//")]
    [InlineData(@".\")]
    [InlineData(@".\./")]
    public void ExtractsFilesAfterAnEmptyRootDirectoryMarker(string marker)
    {
        using var archive = OpenArchive((marker, null), (marker + "plugin.txt", "data"));

        PluginManager.ExtractPluginArchive(archive, this.stagingDirectory);

        Assert.Equal("data", File.ReadAllText(Path.Combine(this.stagingDirectory.FullName, "plugin.txt")));
    }

    [Fact]
    public void RejectsRootedNameEvenWhenItNamesAFileInStaging()
    {
        using var archive = OpenArchive((Path.Combine(this.stagingDirectory.FullName, "file.txt"), "data"));

        Assert.Throws<IOException>(() => PluginManager.ExtractPluginArchive(archive, this.stagingDirectory));
        Assert.Empty(this.stagingDirectory.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(".", null)]
    [InlineData(".//.", null)]
    [InlineData("./", "data")]
    [InlineData("././", "data")]
    [InlineData(".//./", "data")]
    [InlineData(@".\", "data")]
    public void RejectsNonMarkerEntriesAtStagingRoot(string name, string? content)
    {
        using var archive = OpenArchive((name, content));

        Assert.Throws<IOException>(() => PluginManager.ExtractPluginArchive(archive, this.stagingDirectory));
        Assert.Empty(this.stagingDirectory.EnumerateFileSystemInfos());
    }

    public void Dispose() => this.stagingDirectory.Delete(true);

    private static ZipArchive OpenArchive(params (string Name, string? Content)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                if (content != null)
                {
                    using var writer = new StreamWriter(entry.Open());
                    writer.Write(content);
                }
            }
        }

        stream.Position = 0;
        return new ZipArchive(stream);
    }
}
