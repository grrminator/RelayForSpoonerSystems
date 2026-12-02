using System.Diagnostics;
using System.Text;

namespace SpoonerRelay;

/// <summary>
/// Makes sure the Spooner telemetry lines are in USER.cfg on the game PC, for when Spooner
/// itself is not installed there. Only adds what is missing; never changes or removes existing lines.
/// </summary>
public static class UserCfg
{
    public const string Header = "; --- Spooner Systems: the game's local telemetry feed. Remove these lines to switch it off. ---";

    static readonly (string Key, string Value)[] Lines =
    {
        ("grpc.client.server.enabled", "1"),
        ("grpc.client.server.address", "127.0.0.1:50051"),
        ("grpc.client.server.port", "50051"),
        ("server.game.telemetry.enabled", "1"),
        ("server.game.telemetry.debug.displayinfo", "1"),
    };

    public enum Result { AlreadyPresent, Added, Failed }

    /// <summary>Checks USER.cfg in the game folder and appends any missing telemetry lines.</summary>
    public static Result Ensure(string gameDir, out string message)
    {
        var path = FindCfg(gameDir);
        try
        {
            string text = File.Exists(path) ? ReadShared(path) : "";
            var present = ExistingKeys(text);
            var missing = Lines.Where(l => !present.Contains(l.Key)).ToList();
            if (missing.Count == 0)
            {
                message = "USER.cfg already has the Spooner telemetry lines.";
                return Result.AlreadyPresent;
            }

            if (File.Exists(path)) Backup(path);

            var sb = new StringBuilder();
            if (text.Length > 0 && !text.EndsWith('\n')) sb.Append("\r\n");
            if (!text.Contains(Header)) { if (text.Length > 0) sb.Append("\r\n"); sb.Append(Header).Append("\r\n"); }
            foreach (var (k, v) in missing) sb.Append(k).Append(" = ").Append(v).Append("\r\n");
            File.AppendAllText(path, sb.ToString(), new UTF8Encoding(false));

            message = $"Added {missing.Count} Spooner telemetry line(s) to USER.cfg (backup saved)."
                      + (GameRunning() ? " Restart Star Citizen for them to take effect." : "");
            Log.Write("[source] " + message + " Added: " + string.Join(", ", missing.Select(m => m.Key)));
            return Result.Added;
        }
        catch (Exception e)
        {
            message = $"Couldn't update USER.cfg: {e.Message}";
            Log.Write("[source] " + message);
            return Result.Failed;
        }
    }

    /// <summary>USER.cfg, matching whatever case the file already uses.</summary>
    static string FindCfg(string gameDir)
    {
        if (Directory.Exists(gameDir))
            foreach (var f in Directory.EnumerateFiles(gameDir, "*.cfg"))
                if (string.Equals(Path.GetFileName(f), "USER.cfg", StringComparison.OrdinalIgnoreCase)) return f;
        return Path.Combine(gameDir, "USER.cfg");
    }

    /// <summary>Keys set on active (non-comment) lines, case-insensitive.</summary>
    static HashSet<string> ExistingKeys(string text)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith("--") || line.StartsWith("//")) continue;
            int eq = line.IndexOf('=');
            var key = (eq >= 0 ? line[..eq] : line.Split(' ', 2)[0]).Trim();
            if (key.Length > 0) keys.Add(key);
        }
        return keys;
    }

    static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }

    public static void Backup(string path, int keep = 5)
    {
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        File.Copy(path, Path.Combine(dir, $"{name}.relay-bak-{DateTime.Now:yyyyMMdd-HHmmss}"), overwrite: true);
        foreach (var old in Directory.GetFiles(dir, name + ".relay-bak-*").OrderByDescending(f => f).Skip(keep))
            try { File.Delete(old); } catch { }
    }

    static bool GameRunning()
    {
        try { return Process.GetProcessesByName("StarCitizen").Length > 0; } catch { return false; }
    }
}
