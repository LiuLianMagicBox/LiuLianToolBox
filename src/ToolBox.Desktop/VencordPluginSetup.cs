using System.Diagnostics;

namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm
{
    private bool preparingVencord;

    private async Task PrepareVencordPlugin()
    {
        if (preparingVencord) return;
        const string repository = "https://github.com/Vendicated/Vencord.git";
        var parent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiuLianToolBox");
        var root = Path.Combine(parent, "Vencord");
        if (!Confirm(text.Format("VencordBuildConsent", root, repository))) return;
        preparingVencord = true;
        VencordTools tools;
        try
        {
            tools = DetectTools();
            var missing = tools.MissingPackages().ToArray();
            if (missing.Length != 0)
            {
                if (!Confirm(text.Format("VencordToolsConsent", string.Join(", ", missing)))) return;
                var winget = VencordTools.Find(tools.SearchPath, "winget.exe") ?? throw new BotError("VencordWingetMissing");
                foreach (var package in missing)
                {
                    closing.Token.ThrowIfCancellationRequested();
                    var install = new ProcessStartInfo(winget) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory };
                    foreach (var arg in new[] { "install", "--id", package, "--exact", "--source", "winget",
                        "--no-upgrade", "--accept-package-agreements", "--accept-source-agreements" })
                        install.ArgumentList.Add(arg);
                    using var installer = Process.Start(install);
                    if (installer is null) throw new BotError("VencordToolsFailed");
                    await installer.WaitForExitAsync(closing.Token);
                    if (installer.ExitCode != 0) throw new BotError("VencordToolsFailed");
                }
                tools = DetectTools();
                if (tools.MissingPackages().Any()) throw new BotError("VencordToolsFailed");
            }
            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(parent);
                var clone = new ProcessStartInfo(tools.Git!) { WorkingDirectory = parent, UseShellExecute = false };
                foreach (var arg in new[] { "clone", "--depth=1", "--", repository, "Vencord" })
                    clone.ArgumentList.Add(arg);
                try
                {
                    using var git = Process.Start(clone);
                    if (git is null) throw new BotError("VencordCloneFailed");
                    await git.WaitForExitAsync(closing.Token);
                    if (git.ExitCode != 0) throw new BotError("VencordCloneFailed");
                }
                catch (System.ComponentModel.Win32Exception) { throw new BotError("VencordCloneFailed"); }
            }
            var origin = new ProcessStartInfo(tools.Git!)
            {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                Arguments = "config --local --get remote.origin.url"
            };
            using (var check = Process.Start(origin))
            {
                if (check is null) throw new BotError("VencordCheckoutInvalid");
                var url = await check.StandardOutput.ReadToEndAsync(closing.Token);
                await check.WaitForExitAsync(closing.Token);
                if (!Directory.Exists(Path.Combine(root, ".git")) || check.ExitCode != 0 || url.TrimEnd() != repository)
                    throw new BotError("VencordCheckoutInvalid");
            }
            await Task.Run(() => VencordPluginPackage.InstallSources(root));
            if (closing.IsCancellationRequested) return;
            if (!await RunPnpm("install --frozen-lockfile")) throw new BotError("VencordInstallFailed");
            if (!await RunPnpm("build") || !await Task.Run(() => VencordPluginPackage.Bundled(root)))
                throw new BotError("VencordBuildFailed");
            if (closing.IsCancellationRequested) return;
            if (!Confirm(text["VencordInjectConsent"]))
            {
                MessageBox.Show(this, text.Format("VencordInjectLater", root), text["VencordSetup"]);
                return;
            }
            if (!await RunPnpm("inject")) throw new BotError("LaunchFailed");
            // The Vencord installer is interactive. Its exit code does not prove Discord is using this build.
            if (!closing.IsCancellationRequested) MessageBox.Show(this, text["VencordFinish"], text["VencordSetup"]);
        }
        finally { preparingVencord = false; }

        bool Confirm(string message) => MessageBox.Show(this, message, text["VencordSetup"], MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        async Task<bool> RunPnpm(string script)
        {
            var pnpm = tools.Pnpm!;
            var start = pnpm.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo(pnpm, script)
                : new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /v:off /s /c \"\"%TOOLBOX_PNPM%\" {script}\"");
            start.WorkingDirectory = root;
            start.UseShellExecute = false;
            start.Environment["PATH"] = tools.SearchPath;
            start.Environment["TOOLBOX_PNPM"] = pnpm;
            using var proc = Process.Start(start);
            if (proc is null) return false;
            await proc.WaitForExitAsync(closing.Token);
            return proc.ExitCode == 0;
        }
    }
    private static VencordTools DetectTools()
    {
        // Installers update persistent PATH, not the environment of this already-running process.
        var path = string.Join(Path.PathSeparator, Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine),
            Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps"));
        return new(Environment.ExpandEnvironmentVariables(path));
    }
}
