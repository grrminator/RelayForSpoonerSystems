using System.Net;
using System.Net.Sockets;

namespace SpoonerRelay;

/// <summary>Settings window: pick the PC's role, the Star Citizen folder (game PC) or the peer + mirror folder (Spooner PC).</summary>
public sealed class SettingsForm : Form
{
    readonly RelayConfig cfg;

    readonly RadioButton rbSource = new() { Text = "This is the GAME PC (Star Citizen runs here)", AutoSize = true };
    readonly RadioButton rbSink = new() { Text = "This is the SPOONER PC (Spooner runs here)", AutoSize = true };

    readonly TextBox tbToken = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right };
    readonly NumericUpDown numPort = new() { Minimum = 1024, Maximum = 65535, Width = 90, Anchor = AnchorStyles.Left };

    // game PC
    readonly GroupBox grpSource = NewGroup("Game PC");
    readonly CheckBox cbKeys = new() { Text = "Press keys sent from the Spooner PC (only into Star Citizen, only while it's in front)", AutoSize = true };
    readonly CheckBox cbEnsure = new() { Text = "Add Spooner's telemetry lines to USER.cfg if missing (5.0: also switch telemetry on in the game's Options)", AutoSize = true };
    readonly TextBox tbGameDir = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right };
    readonly Label lblGameDirCheck = Hint("");
    readonly Label lblMyIp = Hint("");

    // Spooner PC
    readonly GroupBox grpSink = NewGroup("Spooner PC");
    readonly TextBox tbHost = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right };
    readonly TextBox tbMirror = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right };
    readonly CheckBox cbStandIn = new() { Text = "Show the game as running in Spooner while it runs on the game PC", AutoSize = true };

    public SettingsForm(RelayConfig c)
    {
        cfg = c;
        SuspendLayout();
        Text = "Spooner Relay - Settings";
        Icon = AppIcon.Large;
        Font = new Font("Segoe UI", 9f);
        AutoScaleMode = AutoScaleMode.Dpi;            // scale with Windows display scaling (125%, 150%...)
        AutoScaleDimensions = new SizeF(96f, 96f);
        FormBorderStyle = FormBorderStyle.Sizable;     // user can resize; everything stretches with it
        MaximizeBox = true; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        TopMost = true;
        ClientSize = new Size(640, 560);
        MinimumSize = new Size(480, 360);

        // Bottom button bar stays pinned; everything else lives in a scrollable, stretching table.
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 0) };
        var save = new Button { Text = "Save && Start", AutoSize = true, MinimumSize = new Size(110, 0) };
        save.Click += (_, _) => SaveAndClose();
        buttons.Controls.Add(cancel); buttons.Controls.Add(save);
        AcceptButton = save; CancelButton = cancel;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(12, 12, 12, 0),
            GrowStyle = TableLayoutPanelGrowStyle.AddRows,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Controls.Add(root);      // Fill must be added before Bottom so docking order is right
        Controls.Add(buttons);

        root.Controls.Add(rbSource);
        root.Controls.Add(rbSink);

        // --- Game PC group ---
        var gs = NewGrid();
        var browseGame = new Button { Text = "Browse...", AutoSize = true };
        browseGame.Click += (_, _) => Browse(tbGameDir, "Select your Star Citizen folder (usually ...\\StarCitizen\\LIVE)");
        var detect = new Button { Text = "Auto-detect", AutoSize = true };
        detect.Click += (_, _) =>
        {
            var d = RelayConfig.DetectScDir();
            if (d != null) tbGameDir.Text = d;
            else MessageBox.Show(this, "Couldn't find Star Citizen in the usual places. Use Browse to pick the LIVE folder.", Text);
        };
        gs.Controls.Add(Caption("Star Citizen folder:"), 0, 0);
        gs.Controls.Add(tbGameDir, 1, 0);
        gs.Controls.Add(Row(browseGame, detect), 2, 0);
        gs.Controls.Add(lblGameDirCheck, 1, 1); gs.SetColumnSpan(lblGameDirCheck, 2);
        gs.Controls.Add(lblMyIp, 1, 2);         gs.SetColumnSpan(lblMyIp, 2);
        gs.Controls.Add(cbEnsure, 0, 3);        gs.SetColumnSpan(cbEnsure, 3);
        var ensureHint = Hint("A backup of USER.cfg is saved first. Lines already there are never changed.");
        gs.Controls.Add(ensureHint, 0, 4);      gs.SetColumnSpan(ensureHint, 3);
        gs.Controls.Add(cbKeys, 0, 5);          gs.SetColumnSpan(cbKeys, 3);
        grpSource.Controls.Add(gs);
        root.Controls.Add(grpSource);
        tbGameDir.TextChanged += (_, _) => CheckGameDir();

        // --- Spooner PC group ---
        var ks = NewGrid();
        var browseMirror = new Button { Text = "Browse...", AutoSize = true };
        browseMirror.Click += (_, _) => Browse(tbMirror, "Select the local mirror folder (point Spooner at this folder)");
        var test = new Button { Text = "Test connection", AutoSize = true };
        test.Click += async (_, _) => await TestConnection(test);
        ks.Controls.Add(Caption("Game PC address:"), 0, 0);
        ks.Controls.Add(tbHost, 1, 0);
        ks.Controls.Add(test, 2, 0);
        ks.Controls.Add(Caption("Mirror folder:"), 0, 1);
        ks.Controls.Add(tbMirror, 1, 1);
        ks.Controls.Add(browseMirror, 2, 1);
        var mirrorHint = Hint("In Spooner, add the folder that holds this mirror folder (e.g. SpoonerMirror, not SpoonerMirror\\LIVE).");
        ks.Controls.Add(mirrorHint, 1, 2); ks.SetColumnSpan(mirrorHint, 2);
        ks.Controls.Add(cbStandIn, 0, 3); ks.SetColumnSpan(cbStandIn, 3);
        var standInHint = Hint("While the real game runs, a stand-in StarCitizen.exe from the mirror's Bin64 folder shows a small \"keys\" window. Keep that window in front: Spooner then presses its buttons into it and the relay passes the keys to the game PC.");
        ks.Controls.Add(standInHint, 0, 4); ks.SetColumnSpan(standInHint, 3);
        grpSink.Controls.Add(ks);
        root.Controls.Add(grpSink);

        // --- shared ---
        var grpShared = NewGroup("Both PCs");
        var sh = NewGrid();
        var copy = new Button { Text = "Copy", AutoSize = true };
        copy.Click += (_, _) => { if (tbToken.Text.Length > 0) Clipboard.SetText(tbToken.Text); };
        var regen = new Button { Text = "New", AutoSize = true };
        regen.Click += (_, _) => tbToken.Text = RelayConfig.NewToken();
        sh.Controls.Add(Caption("Shared token:"), 0, 0);
        sh.Controls.Add(tbToken, 1, 0);
        sh.Controls.Add(Row(copy, regen), 2, 0);
        sh.Controls.Add(Caption("Relay port:"), 0, 1);
        sh.Controls.Add(numPort, 1, 1);
        var sharedHint = Hint("The token and port must be the same on both PCs.");
        sh.Controls.Add(sharedHint, 1, 2); sh.SetColumnSpan(sharedHint, 2);
        grpShared.Controls.Add(sh);
        root.Controls.Add(grpShared);

        // keep wrapping labels as wide as the window allows
        root.SizeChanged += (_, _) => FitLabels(root);
        Shown += (_, _) => FitLabels(root);

        // load values
        rbSource.Checked = cfg.Mode != "sink";
        rbSink.Checked = cfg.Mode == "sink";
        tbGameDir.Text = cfg.GameDir;
        cbEnsure.Checked = cfg.EnsureTelemetryLines;
        cbKeys.Checked = cfg.AcceptKeys;
        tbHost.Text = cfg.RemoteHost;
        tbMirror.Text = cfg.MirrorDir;
        cbStandIn.Checked = cfg.StandIn;
        tbToken.Text = cfg.Token;
        numPort.Value = Math.Clamp(cfg.RelayPort, 1024, 65535);
        lblMyIp.Text = "This PC's LAN address (enter it on the Spooner PC): " + LanAddresses();

        rbSource.CheckedChanged += (_, _) => UpdateMode();
        UpdateMode();
        CheckGameDir();
        ResumeLayout(true);
    }

    // ---------- layout helpers ----------

    static GroupBox NewGroup(string title) => new()
    {
        Text = title, Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
        Padding = new Padding(8), Margin = new Padding(0, 6, 0, 6),
    };

    /// <summary>3 columns: caption (fits text) | input (stretches) | buttons (fit).</summary>
    static TableLayoutPanel NewGrid()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        return t;
    }

    static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 3, 3) };

    /// <summary>Grey help text that wraps to the window width (see FitLabels).</summary>
    static Label Hint(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Left,
        Margin = new Padding(3, 2, 3, 6), Tag = "wrap",
    };

    static FlowLayoutPanel Row(params Control[] controls)
    {
        var f = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Left };
        f.Controls.AddRange(controls);
        return f;
    }

    void FitLabels(Control root)
    {
        // Leave room for the scrollbar and group padding; labels wrap at this width.
        int w = Math.Max(150, root.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 60);
        void Walk(Control c)
        {
            foreach (Control child in c.Controls)
            {
                if (child is Label l && Equals(l.Tag, "wrap")) l.MaximumSize = new Size(w, 0);
                Walk(child);
            }
        }
        Walk(root);
    }

    void UpdateMode()
    {
        grpSource.Enabled = rbSource.Checked;
        grpSink.Enabled = rbSink.Checked;
    }

    void CheckGameDir()
    {
        var d = tbGameDir.Text.Trim();
        if (RelayConfig.LooksLikeScDir(d)) { lblGameDirCheck.Text = "✓ Star Citizen folder found"; lblGameDirCheck.ForeColor = Color.ForestGreen; }
        else if (Directory.Exists(d)) { lblGameDirCheck.Text = "⚠ No Game.log, Data.p4k or Bin64 here. Pick the LIVE folder."; lblGameDirCheck.ForeColor = Color.DarkOrange; }
        else { lblGameDirCheck.Text = "✗ Folder does not exist"; lblGameDirCheck.ForeColor = Color.Firebrick; }
    }

    void Browse(TextBox target, string description)
    {
        using var dlg = new FolderBrowserDialog { Description = description, UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (Directory.Exists(target.Text)) dlg.InitialDirectory = target.Text;
        if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.SelectedPath;
    }

    async Task TestConnection(Button b)
    {
        var host = tbHost.Text.Trim();
        if (host.Length == 0) { MessageBox.Show(this, "Enter the game PC's address first.", Text); return; }
        b.Enabled = false; var old = b.Text; b.Text = "Testing...";
        try
        {
            // "ping" is not a real channel: the server checks the token, replies OK, then closes.
            var conn = await Proto.Connect(host, (int)numPort.Value, tbToken.Text.Trim(), "ping", CancellationToken.None);
            if (conn != null) { conn.Value.C.Dispose(); MessageBox.Show(this, "Connected to the game PC and the token matches.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }
            else MessageBox.Show(this,
                $"Couldn't connect to {host}:{numPort.Value}.\n\nCheck that:\n• Spooner Relay is running on the game PC in Game PC mode\n• the token and port match on both PCs\n• the firewall rule is added on the game PC",
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { b.Text = old; b.Enabled = true; }
    }

    void SaveAndClose()
    {
        var token = tbToken.Text.Trim();
        if (token.Length < 16) { MessageBox.Show(this, "The token must be at least 16 characters.", Text); return; }
        if (rbSource.Checked)
        {
            var d = tbGameDir.Text.Trim();
            if (!Directory.Exists(d)) { MessageBox.Show(this, "That Star Citizen folder doesn't exist.", Text); return; }
            if (!RelayConfig.LooksLikeScDir(d) &&
                MessageBox.Show(this, "This folder doesn't look like a Star Citizen LIVE folder (no Game.log, Data.p4k or Bin64\\StarCitizen.exe).\n\nUse it anyway?",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        }
        else
        {
            if (tbHost.Text.Trim().Length == 0) { MessageBox.Show(this, "Enter the game PC's address.", Text); return; }
            if (tbMirror.Text.Trim().Length == 0) { MessageBox.Show(this, "Choose a mirror folder.", Text); return; }
        }

        cfg.Mode = rbSource.Checked ? "source" : "sink";
        cfg.Token = token;
        cfg.RelayPort = (int)numPort.Value;
        cfg.GameDir = tbGameDir.Text.Trim();
        cfg.EnsureTelemetryLines = cbEnsure.Checked;
        cfg.AcceptKeys = cbKeys.Checked;
        cfg.RemoteHost = tbHost.Text.Trim();
        cfg.MirrorDir = tbMirror.Text.Trim();
        cfg.StandIn = cbStandIn.Checked;
        try { cfg.Save(); }
        catch (Exception e) { MessageBox.Show(this, "Couldn't save settings: " + e.Message, Text); return; }
        DialogResult = DialogResult.OK;
        Close();
    }

    static string LanAddresses()
    {
        try
        {
            var ips = Dns.GetHostAddresses(Dns.GetHostName())
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && Proto.IsLan(a))
                .Select(a => a.ToString()).Distinct().ToArray();
            return ips.Length > 0 ? string.Join(", ", ips) : "(not found)";
        }
        catch { return "(not found)"; }
    }
}
