using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class VencordToolsTests
{
    [Fact]
    public void OnlyMissingPackagesAreRequestedAndNewToolsAreDetectedOnRescan()
    {
        var dir = Directory.CreateTempSubdirectory("toolbox-path-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "git.exe"), "");
            File.WriteAllText(Path.Combine(dir.FullName, "pnpm.cmd"), "");
            var path = $"\"{dir.FullName}\"";
            Assert.Equal(new[] { "OpenJS.NodeJS.LTS" }, new VencordTools(path).MissingPackages());
            File.WriteAllText(Path.Combine(dir.FullName, "node.exe"), "");
            Assert.Empty(new VencordTools(path).MissingPackages());
            File.Delete(Path.Combine(dir.FullName, "pnpm.cmd"));
            Assert.Equal(new[] { "pnpm.pnpm" }, new VencordTools(path).MissingPackages());
        }
        finally { dir.Delete(true); }
    }
}
