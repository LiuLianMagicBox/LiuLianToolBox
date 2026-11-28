using System.ComponentModel;
using System.Diagnostics;

namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm
{
    private const long UpdateCheckIntervalMs = 6 * 60 * 60 * 1000L;
    private readonly GitHubReleaseClient releases = new();
    private ReleaseUpdate? availableUpdate;
    private long nextUpdateCheck;
    private bool updateBusy;
    private string? updateStatus = "UpdateNotChecked";
    private (Label Available, Label Status, ToolButton Check, ToolButton Install)? updateView;

    private void OpenUpdatePage()
    {
        Navigate("Info");
        OpenWindow();
    }

    private void SoftwareInfoPage()
    {
        MessageCard(Glyph.Info, text.Format("Version", Application.ProductVersion.Split('+')[0]));
        var card = Card("Updates", Glyph.Refresh);
        var available = Note(card, "", false);
        var status = Note(card, "");
        var buttons = Actions(card);
        var check = ButtonFor(buttons, "UpdateCheck", Glyph.Refresh, () => CheckForUpdate(automatic: false));
        var install = ButtonFor(buttons, "UpdateInstall", Glyph.Arrow, InstallUpdate, ButtonKind.Primary);
        updateView = (available, status, check, install);
        RefreshUpdateView();
    }

    private void RefreshUpdateView()
    {
        if (updateView is not { } view || closing.IsCancellationRequested) return;
        view.Available.Text = availableUpdate is { } update ? text.Format("UpdateAvailable", update.Tag) : "";
        view.Available.Visible = availableUpdate is not null;
        view.Status.Text = updateStatus is { } status ? text[status] : "";
        view.Status.Visible = updateStatus is not null;
        view.Check.Available = !updateBusy;
        view.Install.Visible = availableUpdate is not null;
        view.Install.Available = !updateBusy;
    }

    private async Task CheckForUpdate(bool automatic)
    {
        if (updateBusy || closing.IsCancellationRequested) return;
        var token = closing.Token;
        updateBusy = true;
        updateStatus = "UpdateChecking";
        RefreshUpdateView();
        try
        {
            var assemblyVersion = typeof(MainForm).Assembly.GetName().Version!;
            var installed = new Version(assemblyVersion.Major, assemblyVersion.Minor, assemblyVersion.Build);
            var update = await releases.CheckForUpdateAsync(installed, token);
            if (token.IsCancellationRequested) return;
            var previousTag = availableUpdate?.Tag;
            availableUpdate = update;
            updateStatus = update is null ? "UpdateCurrent" : null;
            if (automatic && update is not null && update.Tag != previousTag)
                Notify(text.Format("UpdateNotification", update.Tag), targetPage: "Info");
        }
        catch (Exception ex) when (UpdateFailure(ex)) { updateStatus = "UpdateCheckFailed"; }
        finally
        {
            nextUpdateCheck = Environment.TickCount64 + UpdateCheckIntervalMs;
            updateBusy = false;
            RefreshUpdateView();
        }
    }

    private async Task InstallUpdate()
    {
        if (updateBusy || closing.IsCancellationRequested || availableUpdate is not { } update) return;
        var token = closing.Token;
        updateBusy = true;
        RefreshUpdateView();
        string? installerPath = null;
        try
        {
            if (MessageBox.Show(this, text.Format("UpdateConsent", update.Tag), text["Updates"],
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes ||
                token.IsCancellationRequested) return;

            updateStatus = "UpdateDownloading";
            RefreshUpdateView();
            installerPath = await releases.DownloadInstallerAsync(update, cancellationToken: token);
            if (token.IsCancellationRequested) return;

            updateStatus = "UpdateStarting";
            RefreshUpdateView();
            using var installer = Process.Start(new ProcessStartInfo(installerPath)
            {
                UseShellExecute = true,
                Arguments = $"/TOOLBOXUPDATEPID={Environment.ProcessId}"
            });
            if (installer is null)
            {
                updateStatus = "UpdateStartFailed";
                return;
            }
            installerPath = null; // The installer needs the verified file after this process exits.
        }
        catch (Exception ex) when (UpdateFailure(ex) || ex is Win32Exception or InvalidOperationException)
        {
            updateStatus = installerPath is null ? "UpdateDownloadFailed" : "UpdateStartFailed";
            return;
        }
        finally
        {
            if (installerPath is not null)
            {
                try { File.Delete(installerPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            updateBusy = false;
            RefreshUpdateView();
        }
        exiting = true;
        Close();
    }

    private static bool UpdateFailure(Exception ex) => ex is HttpRequestException or IOException or InvalidDataException or
        UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException;
}
