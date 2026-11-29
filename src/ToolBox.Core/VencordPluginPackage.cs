using System.Text.Json;

namespace LiuLian.ToolBox;

internal static class VencordPluginPackage
{
    private const string Folder = "liuLianAutoShare.discordDesktop";
    private static readonly string[] Files = ["index.ts", "driver.ts", "lease.ts", "native.ts"];

    internal static void InstallSources(string root)
    {
        var manifest = Path.Combine(root, "package.json");
        if (!File.Exists(manifest) || !File.Exists(Path.Combine(root, "scripts", "build", "build.mjs")) ||
            !Directory.Exists(Path.Combine(root, "src", "plugins"))) throw new BotError("VencordCheckoutInvalid");
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("name", out var name) ||
                name.ValueKind != JsonValueKind.String || name.GetString() != "vencord") throw new BotError("VencordCheckoutInvalid");
        }
        catch (JsonException) { throw new BotError("VencordCheckoutInvalid"); }
        var plugins = Path.Combine(root, "src", "userplugins");
        var dest = Path.Combine(plugins, Folder);
        if (Directory.Exists(Path.Combine(plugins, "liuLianAutoShare"))) throw new BotError("VencordSourceConflict");
        Directory.CreateDirectory(dest);
        foreach (var file in Files)
        {
            var path = Path.Combine(dest, file);
            if (File.Exists(path))
            {
                // A manually installed plugin may have local changes. Never overwrite it.
                using var resource = typeof(VencordPluginPackage).Assembly.GetManifestResourceStream($"VencordPlugin.{file}")!;
                using var reader = new StreamReader(resource);
                if (File.ReadAllText(path).ReplaceLineEndings("\n") != reader.ReadToEnd().ReplaceLineEndings("\n"))
                    throw new BotError("VencordSourceConflict");
            }
        }
        foreach (var file in Files)
        {
            var path = Path.Combine(dest, file);
            if (File.Exists(path)) continue;
            using var resource = typeof(VencordPluginPackage).Assembly.GetManifestResourceStream($"VencordPlugin.{file}")!;
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            resource.CopyTo(output);
        }
    }

    internal static bool Bundled(string root) => Contains(root, "renderer.js", "LiuLianAutoShare.lastAttempt") && Contains(root, "patcher.js", "vencord-share.json");

    private static bool Contains(string root, string file, string marker)
    {
        var path = Path.Combine(root, "dist", file);
        return File.Exists(path) && File.ReadAllText(path).Contains(marker, StringComparison.Ordinal);
    }
}
