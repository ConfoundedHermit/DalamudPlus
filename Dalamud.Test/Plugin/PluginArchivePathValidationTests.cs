using System.IO;

using Dalamud.Plugin.Internal;

using Xunit;

namespace Dalamud.Test.Plugin;

public class PluginArchivePathValidationTests
{
    [Fact]
    public void RequiresADirectoryBoundaryNotJustASharedPrefix()
    {
        var parent = Path.GetFullPath("archive-path-fixture");
        var staging = Path.Combine(parent, "staging");
        var stagingRoot = staging + Path.DirectorySeparatorChar;
        var descendant = Path.Combine(staging, "plugin.txt");
        var sibling = Path.Combine(parent, "staging-sibling", "plugin.txt");

        Assert.Equal(descendant, PluginManager.ValidatePluginArchiveDestination(stagingRoot, descendant));
        Assert.Throws<IOException>(() => PluginManager.ValidatePluginArchiveDestination(stagingRoot, sibling));
        Assert.Throws<IOException>(() => PluginManager.ValidatePluginArchiveDestination(staging, sibling));
    }
}
