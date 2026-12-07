using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SpoonerRelay;

/// <summary>
/// Keeps the game's saved control profiles folder (user\client\0\Controls\Mappings, the *.xml files there) in step
/// between the game PC and the mirror. Spooner's KEYBINDS tab saves and loads profiles there.
///
/// Same rule as USER.cfg and actionmaps.xml: the GAME PC wins.
///  - On every (re)connect the game PC sends all its profiles, and the mirror adopts them (a mirror file with the same
///    name is replaced). Profiles the game PC deleted while you were away are removed from the mirror too.
///    The mirror sends nothing until that has happened.
///  - After that, a profile saved on the Spooner side (new, or changed) is sent to the game PC. It must be valid XML;
///    an existing file there is backed up first (Mappings\.relay-backups, last 5 per file).
///  - Deletions are never passed to the game PC. A profile deleted on the game PC is removed from the mirror.
///
/// Frames (both directions use 'F'):
///   'F' file:      [u16 BE name length][name, UTF-8][file bytes]
///   'G' gone:      name (game PC -> mirror only)
///   'E' end:       (game PC -> mirror) "that was everything I have" - first one ends the initial sync
/// </summary>
public static class MapsSync
{
    const int MaxFile = 3 * 1024 * 1024;
    const int MaxFiles = 300;
    // Same rule as Spooner's own profile names (KB_PROFILE_FILE), plus no control characters.
    static readonly Regex SafeName = new(@"^[^\\/:*?""<>|\x00-\x1f]{1,120}\.xml$", RegexOptions.IgnoreCase);
    const string KnownFile = ".relay-maps-known";   // mirror only: names that came from the game PC

    public static string MappingsDir(string buildDir) => Path.Combine(buildDir, "user", "client", "0", "Controls", "Mappings");

    public static bool IsSafeName(string n) => SafeName.IsMatch(n) && !n.StartsWith('.') && n.IndexOf("..", StringComparison.Ordinal) < 0;

    public static async Task Run(Stream s, string dir, string side, bool master, CancellationToken ct)
    {
        Directory.CreateDirectory(dir);
        var agreed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // name -> hash both sides have
        var gate = new SemaphoreSlim(1, 1);
        var writeLock = new SemaphoreSlim(1, 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tok = cts.Token;
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (master) synced.SetResult();

        var known = master ? null : LoadKnown(dir);
        var seenFromGame = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // mirror: names in this initial batch

        async Task Send(byte type, byte[] payload)
        {
            await writeLock.WaitAsync(tok);
            try { await Proto.WriteFrame(s, type, payload, tok); }
            finally { writeLock.Release(); }
        }

        async Task SendLoop()
        {
            bool first = true;
            await synced.Task.WaitAsync(tok);
            while (!tok.IsCancellationRequested)
            {
                var now = Scan(dir, side);
                await gate.WaitAsync(tok);
                try
                {
                    foreach (var (name, (hash, data)) in now)
                    {
                        if (agreed.TryGetValue(name, out var h) && h == hash) continue;
                        await Send((byte)'F', Pack(name, data));
                        agreed[name] = hash;
                        if (!first || !master) Log.Write($"[{side}] sent profile {name} ({data.Length} bytes)");
                    }
                    if (master)
                    {
                        foreach (var gone in agreed.Keys.Where(n => !now.ContainsKey(n)).ToList())
                        {
                            await Send((byte)'G', Encoding.UTF8.GetBytes(gone));
                            agreed.Remove(gone);
                            Log.Write($"[{side}] profile {gone} was deleted here - removing it from the mirror");
                        }
                        if (first) { await Send((byte)'E', Array.Empty<byte>()); Log.Write($"[{side}] sent {now.Count} control profile(s)"); }
                    }
                    // Mirror: a deleted profile is not passed on (the game PC keeps its copy).
                    else foreach (var gone in agreed.Keys.Where(n => !now.ContainsKey(n)).ToList()) agreed.Remove(gone);
                }
                finally { gate.Release(); }
                first = false;
                await Task.Delay(1500, tok);
            }
        }

        async Task ReceiveLoop()
        {
            while (!tok.IsCancellationRequested)
            {
                var f = await Proto.ReadFrame(s, tok);
                if (f == null) return;
                var (type, p) = f.Value;
                await gate.WaitAsync(tok);
                try
                {
                    if (type == (byte)'F')
                    {
                        if (!Unpack(p, out var name, out var data)) { Log.Write($"[{side}] ignored a bad profile frame"); continue; }
                        var path = Path.Combine(dir, name);
                        string h = Hash(data);
                        byte[]? local = File.Exists(path) ? ReadShared(path) : null;
                        if (local != null && Hash(local) == h) { agreed[name] = h; if (!master) seenFromGame.Add(name); continue; }
                        if (master)
                        {
                            try { System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(data).TrimStart('﻿')); }
                            catch (Exception e) { Log.Write($"[{side}] refused profile {name} from the Spooner side: not valid XML ({e.Message})"); continue; }
                            if (local != null) Backup(dir, path);
                        }
                        WriteAtomic(path, data);
                        agreed[name] = h;
                        if (!master) { seenFromGame.Add(name); known!.Add(name); SaveKnown(dir, known); }
                        Log.Write($"[{side}] {(local == null ? "added" : "updated")} profile {name} from {(master ? "the Spooner side" : "the game PC")}");
                    }
                    else if (type == (byte)'G' && !master)
                    {
                        var name = Encoding.UTF8.GetString(p);
                        if (!IsSafeName(name)) continue;
                        try { File.Delete(Path.Combine(dir, name)); } catch (IOException) { }
                        agreed.Remove(name); known!.Remove(name); SaveKnown(dir, known);
                        Log.Write($"[{side}] removed profile {name} (deleted on the game PC)");
                    }
                    else if (type == (byte)'E' && !master && !synced.Task.IsCompleted)
                    {
                        // Profiles the game PC sent before but no longer has were deleted there while we were away.
                        foreach (var name in known!.Where(n => !seenFromGame.Contains(n)).ToList())
                        {
                            try { File.Delete(Path.Combine(dir, name)); } catch (IOException) { }
                            known!.Remove(name);
                            Log.Write($"[{side}] removed profile {name} (no longer on the game PC)");
                        }
                        SaveKnown(dir, known!);
                        synced.TrySetResult();   // now in step; profiles made only on this side get sent up next
                    }
                }
                finally { gate.Release(); }
            }
        }

        var send = SendLoop();
        var recv = ReceiveLoop();
        await Task.WhenAny(send, recv);
        cts.Cancel();
        if (recv.IsFaulted) await recv;
        if (send.IsFaulted) await send;
    }

    static Dictionary<string, (string Hash, byte[] Data)> Scan(string dir, string side)
    {
        var r = new Dictionary<string, (string, byte[])>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return r;
        foreach (var path in Directory.EnumerateFiles(dir, "*.xml").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(path);
            if (!IsSafeName(name)) continue;
            if (r.Count >= MaxFiles) { Log.Write($"[{side}] more than {MaxFiles} control profiles - the rest are not synced"); break; }
            try
            {
                if (new FileInfo(path).Length > MaxFile) continue;
                var d = ReadShared(path);
                r[name] = (Hash(d), d);
            }
            catch (IOException) { }   // being written right now: picked up on the next pass
        }
        return r;
    }

    static byte[] Pack(string name, byte[] data)
    {
        var n = Encoding.UTF8.GetBytes(name);
        var p = new byte[2 + n.Length + data.Length];
        p[0] = (byte)(n.Length >> 8); p[1] = (byte)n.Length;
        n.CopyTo(p, 2); data.CopyTo(p, 2 + n.Length);
        return p;
    }

    static bool Unpack(byte[] p, out string name, out byte[] data)
    {
        name = ""; data = Array.Empty<byte>();
        if (p.Length < 2) return false;
        int nl = (p[0] << 8) | p[1];
        if (nl == 0 || 2 + nl > p.Length) return false;
        name = Encoding.UTF8.GetString(p, 2, nl);
        data = p[(2 + nl)..];
        return IsSafeName(name) && data.Length <= MaxFile;
    }

    static void Backup(string dir, string path)
    {
        var bdir = Path.Combine(dir, ".relay-backups");
        Directory.CreateDirectory(bdir);
        var name = Path.GetFileName(path);
        File.Copy(path, Path.Combine(bdir, $"{name}.{DateTime.Now:yyyyMMdd-HHmmss}"), overwrite: true);
        foreach (var old in Directory.GetFiles(bdir, name + ".*").OrderByDescending(f => f).Skip(5))
            try { File.Delete(old); } catch { }
    }

    static void WriteAtomic(string path, byte[] data)
    {
        var tmp = path + ".relay-tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
    }

    static HashSet<string> LoadKnown(string dir)
    {
        try { return File.ReadAllLines(Path.Combine(dir, KnownFile)).Where(IsSafeName).ToHashSet(StringComparer.OrdinalIgnoreCase); }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    static void SaveKnown(string dir, HashSet<string> known)
    {
        try { File.WriteAllLines(Path.Combine(dir, KnownFile), known.OrderBy(n => n)); } catch { }
    }

    static string Hash(byte[] d) => Convert.ToHexString(SHA256.HashData(d));

    static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }
}
