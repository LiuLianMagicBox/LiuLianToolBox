using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class VencordPluginPackageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("toolbox-plugin-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void InvalidCheckoutDoesNotAcquireAUserpluginsDirectory()
    {
        Assert.Equal("VencordCheckoutInvalid", Assert.Throws<BotError>(() => VencordPluginPackage.InstallSources(root)).Code);
        Assert.False(Directory.Exists(Path.Combine(root, "src")));
    }

    [Fact]
    public void RepairRestoresMissingFilesWithoutOverwritingUserEdits()
    {
        File.WriteAllText(Path.Combine(root, "package.json"), """{"name":"vencord"}""");
        Directory.CreateDirectory(Path.Combine(root, "src", "plugins"));
        var scripts = Directory.CreateDirectory(Path.Combine(root, "scripts", "build"));
        File.WriteAllText(Path.Combine(scripts.FullName, "build.mjs"), "");
        VencordPluginPackage.InstallSources(root);
        var plugin = Path.Combine(root, "src", "userplugins", "liuLianAutoShare.discordDesktop");
        var driver = Path.Combine(plugin, "driver.ts");
        var original = File.ReadAllBytes(driver);
        File.Delete(driver);
        VencordPluginPackage.InstallSources(root);
        Assert.Equal(original, File.ReadAllBytes(driver));
        File.WriteAllText(Path.Combine(plugin, "native.ts"), "local modifications");
        File.Delete(driver);
        Assert.Equal("VencordSourceConflict", Assert.Throws<BotError>(() => VencordPluginPackage.InstallSources(root)).Code);
        Assert.Equal("local modifications", File.ReadAllText(Path.Combine(plugin, "native.ts")));
        Assert.False(File.Exists(driver));
    }
}
