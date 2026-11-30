namespace LiuLian.ToolBox;

internal sealed class VencordTools(string searchPath)
{
    internal string SearchPath { get; } = searchPath;
    internal string? Git { get; } = Find(searchPath, "git.exe");
    internal string? Node { get; } = Find(searchPath, "node.exe");
    internal string? Pnpm { get; } = Find(searchPath, "pnpm.exe", "pnpm.cmd", "pnpm.bat");

    internal IEnumerable<string> MissingPackages()
    {
        if (Git is null) yield return "Git.Git";
        if (Node is null) yield return "OpenJS.NodeJS.LTS";
        if (Pnpm is null) yield return "pnpm.pnpm";
    }

    internal static string? Find(string searchPath, params string[] names)
    {
        foreach (var part in searchPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            foreach (var name in names)
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }
}
