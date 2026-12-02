using System.Diagnostics;
using Microsoft.Win32;

namespace SpoonerRelay;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // Launched as the stand-in StarCitizen.exe in the mirror's Bin64: no tray, no window, just idle.
        if (StandIn.IsStandInLaunch(args)) { StandIn.RunAsStandIn(args); return; }

        using var single = new Mutex(true, @"Local\SpoonerRelay", out bool first);
        if (!first) { MessageBox.Show("Spooner Relay is already running (check the system tray).", "Spooner Relay"); return; }
        Log.Init();
        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApp());
    }
}

sealed class TrayApp : ApplicationContext
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    readonly NotifyIcon icon;
    readonly ToolStripMenuItem statusItem = new("Starting...") { Enabled = false };
    readonly ToolStripMenuItem autoStart = new("Start with Windows") { CheckOnClick = true };
    readonly SynchronizationContext ui;
    CancellationTokenSource? cts;
    RelayConfig cfg = new();

    public TrayApp()
    {
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        var menu = new ContextMenuStrip();
        menu.Items.Add(statusItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Settings...", null, (_, _) => ShowSettings());
        menu.Items.Add("Bring the key window to the front", null, (_, _) =>
        {
            if (cfg.Mode != "sink") { icon!.ShowBalloonTip(4000, "Spooner Relay", "The key window only exists on the Spooner PC, while the game is running.", ToolTipIcon.Info); return; }
            if (!StandIn.BringToFront()) icon!.ShowBalloonTip(4000, "Spooner Relay", "The key window isn't open: it appears while Star Citizen is running on the game PC.", ToolTipIcon.Info);
        });
        menu.Items.Add("Check USER.cfg telemetry lines now", null, (_, _) => CheckUserCfg(verbose: true));
        menu.Items.Add("Open mirror / game folder", null, (_, _) => Open("explorer.exe", cfg.Mode == "sink" ? cfg.MirrorDir : cfg.GameDir));
        menu.Items.Add("View log", null, (_, _) => Open("notepad.exe", Log.Path_));
        menu.Items.Add(autoStart);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => { cts?.Cancel(); StandIn.Stop(); icon!.Visible = false; ExitThread(); });

        using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) autoStart.Checked = k?.GetValue("SpoonerRelay") != null;
        autoStart.CheckedChanged += (_, _) =>
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (autoStart.Checked) k.SetValue("SpoonerRelay", $"\"{Environment.ProcessPath}\"");
            else k.DeleteValue("SpoonerRelay", false);
        };

        icon = new NotifyIcon { Icon = AppIcon.Small, Text = "Spooner Relay", ContextMenuStrip = menu, Visible = true };
        icon.DoubleClick += (_, _) => ShowSettings();
        Status.Changed += () => ui.Post(_ =>
        {
            statusItem.Text = Status.Text;
            icon.Text = Status.Text.Length > 63 ? Status.Text[..63] : Status.Text;
        }, null);
        StartRelay();
    }

    SettingsForm? settingsOpen;

    void ShowSettings()
    {
        if (settingsOpen != null) { settingsOpen.Activate(); return; }
        RelayConfig editable;
        try { editable = RelayConfig.Load(out _); } catch { editable = cfg; }
        using (settingsOpen = new SettingsForm(editable))
        {
            var ok = settingsOpen.ShowDialog() == DialogResult.OK;
            settingsOpen = null;
            if (ok) StartRelay();
        }
    }

    void StartRelay()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        try
        {
            cfg = RelayConfig.Load(out bool created);
            if (created)
            {
                // First run: nothing saved yet, so ask the user where Star Citizen is (or which PC this is).
                Status.Set("Not configured - double-click the tray icon to set up");
                ui.Post(_ => ShowSettings(), null);
                return;
            }
        }
        catch (Exception e) { Status.Set("Settings file is invalid: " + e.Message); return; }

        var err = cfg.Validate();
        if (err != null) { Status.Set("Not running: " + err); Log.Write(err); return; }

        if (cfg.Mode == "source" && cfg.EnsureTelemetryLines) CheckUserCfg(verbose: false);

        var token = cts.Token;
        var c = cfg;
        Task.Run(async () =>
        {
            try { await (c.Mode == "source" ? new Source(c).Run(token) : new Sink(c).Run(token)); }
            catch (OperationCanceledException) { }
            catch (Exception e) { Log.Write("fatal: " + e); Status.Set("Stopped: " + e.Message); }
        });
    }

    /// <summary>Game PC only: add Spooner's telemetry lines to USER.cfg if they're missing.</summary>
    void CheckUserCfg(bool verbose)
    {
        if (cfg.Mode != "source")
        {
            if (verbose) icon.ShowBalloonTip(5000, "Spooner Relay", "This only applies on the game PC. On this PC, Spooner edits the mirror copy and the relay syncs it.", ToolTipIcon.Info);
            return;
        }
        var r = UserCfg.Ensure(cfg.GameDir, out var msg);
        if (r != UserCfg.Result.AlreadyPresent || verbose)
            icon.ShowBalloonTip(6000, "Spooner Relay - USER.cfg", msg,
                r == UserCfg.Result.Failed ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    static void Open(string exe, string arg)
    {
        try { Process.Start(new ProcessStartInfo(exe, $"\"{arg}\"") { UseShellExecute = true }); } catch { }
    }
}

/// <summary>The relay icon (Spooner icon with an R badge), embedded in the exe.</summary>
static class AppIcon
{
    static Icon? Load(Size size)
    {
        try
        {
            using var st = typeof(AppIcon).Assembly.GetManifestResourceStream("SpoonerRelay.relay.ico");
            return st == null ? null : new Icon(st, size);
        }
        catch { return null; }
    }
    /// <summary>Tray size (16 px at 100 %, larger with display scaling).</summary>
    public static Icon Small { get; } = Load(SystemInformation.SmallIconSize) ?? SystemIcons.Application;
    /// <summary>Window title bar / Alt+Tab size.</summary>
    public static Icon Large { get; } = Load(SystemInformation.IconSize) ?? SystemIcons.Application;
}
