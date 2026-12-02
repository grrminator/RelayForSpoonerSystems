using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace SpoonerRelay;

// ============================================================================================
//  Key forwarding
//
//  Spooner PC:  Spooner presses a key -> it lands on the stand-in "StarCitizen.exe" window
//               (KeyCatcherForm) -> named pipe -> relay (KeyPipe) -> "keys" channel -> game PC.
//  Game PC:     KeyInjector presses the same key with SendInput, ONLY while Star Citizen is the
//               window in front, and lets go of every held key if the link drops, the game loses
//               focus, or a key has been held for more than 10 seconds.
//
//  Wire format: frame 'K', 3 bytes: [1 = down, 0 = up][scan code low][scan code high]
//               (scan code set 1; 0x100 = extended key, same convention as Spooner).
// ============================================================================================

/// <summary>The stand-in's window. Keys that reach it are sent to the relay, nothing else happens with them.</summary>
public sealed class KeyCatcherForm : Form
{
    readonly int parentPid;
    readonly Label status = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, AutoSize = false };
    NamedPipeClientStream? pipe;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };

    public KeyCatcherForm(int parentPid)
    {
        this.parentPid = parentPid;
        Text = "Star Citizen - Spooner Relay keys";
        Icon = AppIcon.Large;
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedSingle;   // normal window: shows in the taskbar and Alt+Tab
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(420, 90);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(wa.Left + 16, wa.Bottom - Height - 16);
        BackColor = Color.FromArgb(6, 14, 22);
        ForeColor = Color.FromArgb(95, 216, 245);
        Controls.Add(status);
        status.Click += (_, _) => Activate();

        Activated += (_, _) => ShowState();
        Deactivate += (_, _) => ShowState();
        timer.Tick += (_, _) =>
        {
            try { using var p = Process.GetProcessById(parentPid); if (p.HasExited) Close(); }
            catch { Close(); }                         // relay gone: so are we
            ShowState();
        };
        Shown += (_, _) => { Activate(); ShowState(); };
        timer.Start();
    }

    void ShowState()
    {
        if (ContainsFocus || Form.ActiveForm == this)
        {
            status.ForeColor = Color.FromArgb(51, 209, 185);
            status.Text = "Ready: Spooner's buttons go to the game PC.\nLeave this window in front.";
        }
        else
        {
            status.ForeColor = Color.FromArgb(245, 170, 80);
            status.Text = "Not in front: Spooner's buttons won't reach the game.\nClick here.";
        }
    }

    protected override bool ShowWithoutActivation => false;

    protected override void WndProc(ref Message m)
    {
        const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102, WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, WM_SYSCHAR = 0x106;
        switch (m.Msg)
        {
            case WM_KEYDOWN: case WM_SYSKEYDOWN: case WM_KEYUP: case WM_SYSKEYUP:
                long lp = m.LParam.ToInt64();
                int scan = (int)((lp >> 16) & 0xFF) | (((lp >> 24) & 1) != 0 ? 0x100 : 0);
                bool up = m.Msg == WM_KEYUP || m.Msg == WM_SYSKEYUP;
                bool repeat = !up && ((lp >> 30) & 1) != 0;          // auto-repeat: the game PC already holds it
                if ((scan & 0xFF) != 0 && !repeat) Forward(!up, scan);
                return;                                              // swallowed: no Alt menu, no Alt+F4, no beeps
            case WM_CHAR: case WM_SYSCHAR:
                return;
        }
        base.WndProc(ref m);
    }

    void Forward(bool down, int scan)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (pipe == null || !pipe.IsConnected)
                {
                    pipe?.Dispose();
                    pipe = new NamedPipeClientStream(".", KeyPipe.Name(parentPid), PipeDirection.Out);
                    pipe.Connect(500);
                }
                pipe.Write(new[] { (byte)(down ? 1 : 0), (byte)(scan & 0xFF), (byte)(scan >> 8) });
                pipe.Flush();
                return;
            }
            catch { pipe?.Dispose(); pipe = null; }
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Dispose();
        pipe?.Dispose();
        base.OnFormClosed(e);
    }
}

/// <summary>Spooner PC relay: receives key events from the stand-in window over a local named pipe.</summary>
public static class KeyPipe
{
    public static string Name(int relayPid) => "SpoonerRelay.keys." + relayPid;

    public static readonly Channel<(bool Down, int Scan)> Events =
        Channel.CreateBounded<(bool, int)>(new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.DropOldest });

    public static async Task Run(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Current user only (default pipe security); one stand-in at a time.
                using var server = new NamedPipeServerStream(Name(Environment.ProcessId), PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(ct);
                var buf = new byte[3];
                while (!ct.IsCancellationRequested && await Proto.ReadExact(server, buf, 3, ct))
                    Events.Writer.TryWrite((buf[0] == 1, buf[1] | (buf[2] << 8)));
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Log.Write("[sink] key pipe: " + e.Message); await Task.Delay(500, ct); }
        }
    }

    /// <summary>"keys" channel body on the Spooner PC: send queued key events to the game PC.</summary>
    public static async Task Forward(Stream s, Action<int> counted, CancellationToken ct)
    {
        while (Events.Reader.TryRead(out _)) { }      // drop anything queued while the link was down
        int n = 0;
        await foreach (var (down, scan) in Events.Reader.ReadAllAsync(ct))
        {
            await Proto.WriteFrame(s, (byte)'K', new[] { (byte)(down ? 1 : 0), (byte)(scan & 0xFF), (byte)(scan >> 8) }, ct);
            if (down) counted(++n);
        }
    }
}

/// <summary>Game PC: presses the forwarded keys into Star Citizen.</summary>
public static class KeyInjector
{
    static readonly object L = new();
    static readonly Dictionary<int, long> held = new();     // scan -> when it went down (ms)
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static readonly Queue<long> recentDowns = new();
    static System.Threading.Timer? watchdog;
    static long lastNotFrontLog = -60000;
    const int MaxHoldMs = 10_000, MaxDownsPerSecond = 30;

    public static async Task Serve(Stream s, CancellationToken ct)
    {
        watchdog ??= new System.Threading.Timer(_ => Watch(), null, 250, 250);
        Log.Write("[source] key link from the Spooner PC opened");
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var f = await Proto.ReadFrame(s, ct);
                if (f == null) return;
                if (f.Value.Type != (byte)'K' || f.Value.Payload.Length != 3) continue;
                var p = f.Value.Payload;
                Handle(p[0] == 1, p[1] | (p[2] << 8));
            }
        }
        finally { ReleaseAll("key link closed"); }
    }

    static void Handle(bool down, int scan)
    {
        if ((scan & 0xFF) == 0 || scan > 0x1FF) return;
        lock (L)
        {
            long now = clock.ElapsedMilliseconds;
            if (!down)
            {
                if (held.Remove(scan)) Send(scan, up: true);
                return;
            }
            if (held.ContainsKey(scan)) return;
            if (!GameInFront())
            {
                if (now - lastNotFrontLog > 10_000) { Log.Write("[source] key from the Spooner PC ignored: Star Citizen is not the window in front"); lastNotFrontLog = now; }
                return;
            }
            while (recentDowns.Count > 0 && now - recentDowns.Peek() > 1000) recentDowns.Dequeue();
            if (recentDowns.Count >= MaxDownsPerSecond) return;
            if (!Send(scan, up: false)) return;
            recentDowns.Enqueue(now);
            held[scan] = now;
            Log.Write($"[source] key 0x{scan:X3} pressed from the Spooner PC");
        }
    }

    static void Watch()
    {
        lock (L)
        {
            if (held.Count == 0) return;
            if (!GameInFront()) { ReleaseAllLocked("Star Citizen lost focus"); return; }
            long now = clock.ElapsedMilliseconds;
            foreach (var (scan, since) in held.ToList())
                if (now - since > MaxHoldMs) { held.Remove(scan); Send(scan, up: true); Log.Write($"[source] key 0x{scan:X3} let go after {MaxHoldMs / 1000} s (safety)"); }
        }
    }

    static void ReleaseAll(string why) { lock (L) ReleaseAllLocked(why); }

    static void ReleaseAllLocked(string why)
    {
        if (held.Count == 0) return;
        foreach (var scan in held.Keys.ToList()) Send(scan, up: true);
        Log.Write($"[source] let go of {held.Count} held key(s): {why}");
        held.Clear();
    }

    static bool GameInFront()
    {
        try
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
            if (pid == 0) return false;
            using var p = Process.GetProcessById((int)pid);
            return string.Equals(p.ProcessName, "StarCitizen", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    static bool Send(int scan, bool up)
    {
        const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_SCANCODE = 0x8;
        var input = new INPUT
        {
            type = 1, // INPUT_KEYBOARD
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wScan = (ushort)(scan & 0xFF),
                    dwFlags = KEYEVENTF_SCANCODE | (up ? KEYEVENTF_KEYUP : 0) | ((scan & 0x100) != 0 ? KEYEVENTF_EXTENDEDKEY : 0),
                },
            },
        };
        if (SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>()) == 1) return true;
        Log.Write($"[source] Windows blocked the key (error {Marshal.GetLastWin32Error()}). If Star Citizen runs as administrator, run the relay as administrator too.");
        return false;
    }

    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
}
