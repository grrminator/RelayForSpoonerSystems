using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SpoonerRelay;

/// <summary>
/// The stand-in "StarCitizen.exe" on the Spooner PC.
///
/// Spooner decides whether the game is running by looking for a process called StarCitizen.exe,
/// and decides which game folder it belongs to from that process's path (...\LIVE\Bin64\StarCitizen.exe).
/// The game runs on the other PC, so the relay puts a copy of itself at
/// &lt;mirror&gt;\Bin64\StarCitizen.exe and runs it ONLY while the real game is running on the game PC.
/// It shows one small window (KeyCatcherForm). While that window is in front, Spooner sees Star Citizen
/// "in front", so it presses its keybinds; the keys land on this window and are passed to the relay,
/// which sends them to the game PC. Telemetry still flows through the relay's 127.0.0.1:50051
/// forwarder and the mirrored Game.log, not through this process.
/// </summary>
public static class StandIn
{
    public const string Arg = "--standin";
    static readonly object L = new();
    static Process? proc;
    static string? exePath;

    // ---------- stand-in mode (this process IS the stand-in) ----------

    public static bool IsStandInLaunch(string[] args) =>
        args.Length > 0 && args[0] == Arg ||
        string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "StarCitizen", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shows the key window until the relay that started it goes away (or stops it).</summary>
    public static void RunAsStandIn(string[] args)
    {
        if (args.Length < 2 || !int.TryParse(args[1], out int pid)) return;   // started by hand (double-clicked): just exit
        try { using var parent = Process.GetProcessById(pid); } catch { return; }
        ApplicationConfiguration.Initialize();
        Application.Run(new KeyCatcherForm(pid));
    }

    /// <summary>Tray menu: put the key window in front (the tray click gives the relay the right to do so).</summary>
    public static bool BringToFront()
    {
        lock (L)
        {
            if (proc == null || proc.HasExited) return false;
            proc.Refresh();
            var h = proc.MainWindowHandle;
            if (h == IntPtr.Zero) return false;
            ShowWindow(h, 9 /* SW_RESTORE */);
            return SetForegroundWindow(h);
        }
    }

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int dwProcessId);

    // ---------- relay side (Spooner PC) ----------

    public static void Init(string mirrorDir) => exePath = Path.Combine(mirrorDir, "Bin64", "StarCitizen.exe");

    /// <summary>Puts a copy of this exe at Bin64\StarCitizen.exe (hard link if possible, so it takes no extra space).</summary>
    public static void Prepare()
    {
        if (exePath == null) return;
        var self = Environment.ProcessPath!;
        lock (L)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(exePath)!);
                var src = new FileInfo(self);
                var dst = new FileInfo(exePath);
                if (dst.Exists && dst.Length == src.Length && dst.LastWriteTimeUtc == src.LastWriteTimeUtc) return;  // up to date

                StopLocked();
                KillStrays();
                if (dst.Exists) File.Delete(exePath);
                if (!CreateHardLink(exePath, self, IntPtr.Zero))
                {
                    File.Copy(self, exePath, overwrite: true);            // different drive: real copy
                    File.SetLastWriteTimeUtc(exePath, src.LastWriteTimeUtc);
                    Log.Write("[sink] stand-in StarCitizen.exe copied to " + exePath);
                }
                else Log.Write("[sink] stand-in StarCitizen.exe linked at " + exePath);
            }
            catch (Exception e) { Log.Write("[sink] couldn't prepare stand-in: " + e.Message); }
        }
    }

    /// <summary>Game running on the game PC → stand-in running here, and vice versa.</summary>
    public static void Set(bool running)
    {
        lock (L)
        {
            if (running) StartLocked(); else StopLocked();
        }
    }

    public static void Stop() { lock (L) StopLocked(); }

    static void StartLocked()
    {
        if (exePath == null || !File.Exists(exePath) || new FileInfo(exePath).Length == 0) return;  // not prepared yet
        if (proc != null && !proc.HasExited) return;
        try
        {
            proc = Process.Start(new ProcessStartInfo(exePath)
            {
                ArgumentList = { Arg, Environment.ProcessId.ToString() },
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
            });
            try { AllowSetForegroundWindow(proc!.Id); } catch { }   // let its window come to the front if Windows allows
            Log.Write("[sink] game is running on the game PC - stand-in StarCitizen.exe started");
        }
        catch (Exception e) { Log.Write("[sink] couldn't start stand-in: " + e.Message); }
    }

    static void StopLocked()
    {
        if (proc == null) return;
        try { if (!proc.HasExited) { proc.Kill(); proc.WaitForExit(3000); Log.Write("[sink] stand-in StarCitizen.exe stopped"); } }
        catch { }
        proc.Dispose();
        proc = null;
    }

    /// <summary>Stand-ins left over from a crash. Only ever touches processes running from OUR Bin64 path.</summary>
    static void KillStrays()
    {
        if (exePath == null) return;
        foreach (var p in Process.GetProcessesByName("StarCitizen"))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, exePath, StringComparison.OrdinalIgnoreCase)) { p.Kill(); p.WaitForExit(3000); }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);
}
