namespace LiuLian.ToolBox.Desktop;

internal sealed class IdleNotice : Form
{
    protected override bool ShowWithoutActivation => true;
    private readonly Button dismiss = new() { Dock = DockStyle.Fill };

    internal IdleNotice(Catalog text, Font font, Icon icon)
    {
        Text = "LiuLianToolBox";
        Icon = icon;
        Font = font;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(360, 96);
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = false;
        dismiss.Text = text["IdleNoticePending"];
        dismiss.Click += (_, _) => Close();
        Controls.Add(dismiss);
        AcceptButton = CancelButton = dismiss;
    }

    internal void Confirm(Catalog text) => dismiss.Text = text["IdleNoticeConfirmed"];
}
