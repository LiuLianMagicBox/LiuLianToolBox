using System.Diagnostics;

namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm
{
    private bool preparingVencord;

    private async Task PrepareVencordPlugin()
    {
        if (preparingVencord) return;
        using var picker = new FolderBrowserDialog { Description = text["VencordPick"], UseDescriptionForTitle = true, ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var root = picker.SelectedPath;
        if (!Confirm(text.Format("VencordBuildConsent", root))) return;
        preparingVencord = true;
        try
        {
            await Task.Run(() => VencordPluginPackage.InstallSources(root));
            if (closing.IsCancellationRequested) return;
            if (!await RunPnpm("build") || !await Task.Run(() => VencordPluginPackage.Bundled(root)))
                throw new BotError("VencordBuildFailed");
            if (closing.IsCancellationRequested) return;
            if (Confirm(text["VencordInjectConsent"]) && !await RunPnpm("inject")) throw new BotError("LaunchFailed");
            // The Vencord installer is interactive. Its exit code does not prove Discord is using this build.
            if (!closing.IsCancellationRequested) MessageBox.Show(this, text["VencordFinish"], text["VencordSetup"]);
        }
        finally { preparingVencord = false; }

        bool Confirm(string message) => MessageBox.Show(this, message, text["VencordSetup"], MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        async Task<bool> RunPnpm(string script)
        {
            // Only fixed commands; the user-selected path is never passed through the shell parser.
            using var proc = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c pnpm " + script)
            { WorkingDirectory = root, UseShellExecute = true });
            if (proc is null) return false;
            await proc.WaitForExitAsync(closing.Token);
            return proc.ExitCode == 0;
        }
    }
}
