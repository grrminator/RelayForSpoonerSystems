using System.Security.Cryptography;
using System.Text;

namespace SpoonerRelay;

/// <summary>
/// Keeps one file in step between the game PC and the Spooner PC's mirror. Used for USER.cfg and for
/// the game's keybind file (actionmaps.xml).
///
/// The GAME PC's copy is always the master:
///  - On every (re)connect - including after you switch game folders or builds - the game PC sends its
///    copy (or says it has none) and the Spooner PC adopts it. The Spooner PC sends nothing until that
///    has happened, so a stale mirror can never overwrite a real file.
///  - After that, a change made on the Spooner PC (e.g. Spooner adding its telemetry lines or spare keys)
///    is offered to the game PC. The game PC checks it with <see cref="Guard"/> and, if it refuses,
///    keeps its own copy and sends it back so the mirror matches again.
///  - Every overwrite on either PC is preceded by a timestamped backup (last 5 kept).
/// </summary>
public static class FileSync
{
    const int MaxFile = 3 * 1024 * 1024;

    /// <summary>Game PC only: return null to accept the Spooner PC's copy, or a reason to refuse it.</summary>
    public delegate string? Guard(byte[] ours, byte[] theirs);

    // Frames: 'F' = file contents, 'N' = "I have no such file".
    public static async Task Run(Stream s, string path, string label, string side, bool master, Guard? guard, CancellationToken ct)
    {
        string? lastHash = null;                 // hash of what both sides currently agree on ("-" = no file)
        var gate = new SemaphoreSlim(1, 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tok = cts.Token;
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (master) synced.SetResult();

        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var changed = new SemaphoreSlim(1, 1);   // starts signalled = initial check/send
        using var watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
        };
        void Poke(object? _, EventArgs __) { if (changed.CurrentCount == 0) changed.Release(); }
        watcher.Changed += Poke; watcher.Created += Poke; watcher.Renamed += Poke; watcher.Deleted += Poke;
        watcher.Error += Poke;
        watcher.EnableRaisingEvents = true;

        async Task Send()
        {
            await synced.Task.WaitAsync(tok);
            while (!tok.IsCancellationRequested)
            {
                await changed.WaitAsync(tok);
                await Task.Delay(300, tok);                    // let the writer finish
                if (changed.CurrentCount > 0) changed.Wait(0);
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    try
                    {
                        byte[]? data = File.Exists(path) ? ReadShared(path) : null;
                        if (data != null && data.Length > MaxFile) { Log.Write($"[{side}] {label} is too big to sync"); break; }
                        string h = Hash(data);
                        await gate.WaitAsync(tok);
                        try
                        {
                            if (h != lastHash)
                            {
                                if (data == null)
                                {
                                    // Only the master announces "no file"; a deletion on the Spooner PC is not passed on.
                                    if (master) { await Proto.WriteFrame(s, (byte)'N', Array.Empty<byte>(), tok); lastHash = h; }
                                }
                                else
                                {
                                    await Proto.WriteFrame(s, (byte)'F', data, tok);
                                    lastHash = h;
                                    Log.Write($"[{side}] sent {label} ({data.Length} bytes)");
                                }
                            }
                        }
                        finally { gate.Release(); }
                        break;
                    }
                    catch (IOException) { await Task.Delay(500, tok); }
                }
            }
        }

        async Task Receive()
        {
            while (!tok.IsCancellationRequested)
            {
                var f = await Proto.ReadFrame(s, tok);
                if (f == null) return;
                byte type = f.Value.Type;
                if (type != (byte)'F' && type != (byte)'N') continue;
                byte[]? data = type == (byte)'F' ? f.Value.Payload : null;
                if (data != null && data.Length > MaxFile) continue;
                string h = Hash(data);
                await gate.WaitAsync(tok);
                try
                {
                    if (h == lastHash) continue;
                    byte[]? local = File.Exists(path) ? ReadShared(path) : null;
                    if (Hash(local) == h) { lastHash = h; continue; }

                    if (master)
                    {
                        if (data == null) continue;    // never delete on the game PC
                        var why = local != null && guard != null ? guard(local, data) : null;
                        if (why != null)
                        {
                            Log.Write($"[{side}] kept your {label}: the Spooner PC's copy was refused ({why}). Sending yours back.");
                            lastHash = null;
                            if (changed.CurrentCount == 0) changed.Release();
                            continue;
                        }
                    }

                    if (local != null) UserCfg.Backup(path);
                    if (data == null)
                    {
                        File.Delete(path);             // Spooner PC: the game PC has no such file, so neither does the mirror
                        Log.Write($"[{side}] removed mirror {label} (the game PC has none; backup kept)");
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        var tmp = path + ".relay-tmp";
                        File.WriteAllBytes(tmp, data);
                        File.Move(tmp, path, overwrite: true);
                        Log.Write($"[{side}] applied {label} from {(master ? "the Spooner PC" : "the game PC")} ({data.Length} bytes)");
                    }
                    lastHash = h;
                }
                finally
                {
                    gate.Release();
                    synced.TrySetResult();         // Spooner PC: now in step with the game PC
                }
            }
        }

        var send = Send();
        var recv = Receive();
        await Task.WhenAny(send, recv);
        cts.Cancel();
        if (recv.IsFaulted) await recv;
        if (send.IsFaulted) await send;
    }

    static string Hash(byte[]? d) => d == null ? "-" : Convert.ToHexString(SHA256.HashData(d));

    static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    // ---------- guards (game PC) ----------

    /// <summary>USER.cfg: refuse a copy that would delete any of the game PC's settings lines.</summary>
    public static string? KeepAllCfgLines(byte[] ours, byte[] theirs)
    {
        static HashSet<string> Active(byte[] d) => Encoding.UTF8.GetString(d)
            .Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith(';') && !l.StartsWith("--") && !l.StartsWith("//"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var keep = Active(theirs);
        string theirsText = Encoding.UTF8.GetString(theirs);
        // Spooner (0.1.58+) switches telemetry back on by changing "... = 0" to "... = 1" in place. That replaces a
        // line rather than losing a setting, so it is allowed - but only for those two switches, and only to "on".
        // Spooner 0.2+ also takes out the old 4.x port lines (grpc.client.server.*), because Star Citizen 5.0 uses its
        // own telemetry port: losing those three is allowed too.
        var lost = Active(ours).Where(l => !keep.Contains(l))
            .Where(l => UserCfg.SwitchKey(l) is not string k || !UserCfg.SwitchedOn(theirsText, k))
            .Where(l => UserCfg.OldPortKey(l) == null).ToList();
        return lost.Count == 0 ? null : $"it would remove {lost.Count} of your settings: {string.Join(", ", lost.Take(5))}";
    }

    /// <summary>
    /// actionmaps.xml: the game rewrites this file when it closes, so a change made while it runs would be lost
    /// (and could fight the game). Only accept changes while Star Citizen is closed, and only well-formed XML.
    /// </summary>
    public static string? KeybindsGuard(byte[] ours, byte[] theirs)
    {
        if (GameProcess.Running()) return "Star Citizen is running - change keybinds with the game closed";
        try { System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(theirs).TrimStart('﻿')); }
        catch (Exception e) { return "not valid XML: " + e.Message; }
        return null;
    }

    /// <summary>
    /// attributes.xml (the game's Options, including the telemetry passphrase Spooner 0.1.63+ needs): copied from the
    /// game PC only. Spooner never writes it, and a change on the Spooner side is never applied to the game PC.
    /// </summary>
    public static string? ReadOnlyGuard(byte[] ours, byte[] theirs) => "the game's Options are only copied from the game PC";

    public static string AttributesPath(string buildDir) =>
        Path.Combine(buildDir, "user", "client", "0", "Profiles", "default", "attributes.xml");

    public static string ActionMapsPath(string buildDir) =>
        Path.Combine(buildDir, "user", "client", "0", "Profiles", "default", "actionmaps.xml");
}

public static class GameProcess
{
    public static bool Running()
    {
        var ps = System.Diagnostics.Process.GetProcessesByName("StarCitizen");
        try { return ps.Length > 0; }
        finally { foreach (var p in ps) p.Dispose(); }
    }
}
