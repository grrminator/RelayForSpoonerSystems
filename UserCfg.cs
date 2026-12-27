using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace SpoonerRelay;

/// <summary>
/// Makes sure the Spooner telemetry lines are in USER.cfg on the game PC, for when Spooner
/// itself is not installed there. Adds what is missing, and (like Spooner 0.1.58+) turns the two on/off switches
/// back on if they are set to anything but 1. Never changes or removes any other line.
/// </summary>
public static class UserCfg
{
    public const string Header = "; --- Spooner Systems: the game's local telemetry feed. Remove these lines to switch it off. ---";

    // Star Citizen 5.0 serves telemetry on its own port (2942) once it's switched on in the game's Options. The old
    // grpc.client.server.* "port lines" force the 4.x port instead, and Spooner 0.2+ takes them out by itself, so
    // the relay no longer adds them (OldPortKeys) - it only adds the two lines below if they're missing.
    public static readonly HashSet<string> OldPortKeys = new(StringComparer.OrdinalIgnoreCase)
        { "grpc.client.server.enabled", "grpc.client.server.address", "grpc.client.server.port" };

    static readonly (string Key, string Value)[] Lines =
    {
        ("server.game.telemetry.enabled", "1"),
        ("server.game.telemetry.debug.displayinfo", "1"),
    };

    /// <summary>The telemetry switch (the old port switch is no longer turned on: see OldPortKeys).</summary>
    static readonly Regex Switch = new(@"^\s*(server\.game\.telemetry\.enabled)\s*=\s*([^;\s]*)",
        RegexOptions.IgnoreCase);

    static bool IsOn(string value) => value.Trim('"', '\'').ToLowerInvariant() is "1" or "true";

    /// <summary>If this line is one of the telemetry switches, its key (lower case); otherwise null.</summary>
    public static string? SwitchKey(string line)
    {
        var m = Switch.Match(line);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>If this active line sets one of the old 4.x port lines, its key; otherwise null.</summary>
    public static string? OldPortKey(string line)
    {
        var m = Regex.Match(line, @"^\s*(grpc\.client\.server\.(?:enabled|address|port))\s*=", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>True if the file has the given switch turned on (= 1 / true) on an active line.</summary>
    public static bool SwitchedOn(string text, string key) =>
        text.Split('\n').Select(l => Switch.Match(l))
            .Any(m => m.Success && m.Groups[1].Value.Equals(key, StringComparison.OrdinalIgnoreCase) && IsOn(m.Groups[2].Value));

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

            // A switch that is there but set to 0 (or anything but 1) leaves telemetry off: set it to 1 in place.
            var fixedKeys = new List<string>();
            var parts = text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                var m = Switch.Match(parts[i]);
                if (!m.Success || IsOn(m.Groups[2].Value)) continue;
                bool cr = parts[i].EndsWith('\r');
                parts[i] = m.Groups[1].Value.ToLowerInvariant() + " = 1" + (cr ? "\r" : "");
                fixedKeys.Add(m.Groups[1].Value.ToLowerInvariant());
            }

            if (missing.Count == 0 && fixedKeys.Count == 0)
            {
                message = "USER.cfg already has the Spooner telemetry lines.";
                return Result.AlreadyPresent;
            }

            if (File.Exists(path)) Backup(path);

            var sb = new StringBuilder(string.Join('\n', parts));
            if (missing.Count > 0)
            {
                if (sb.Length > 0 && sb[^1] != '\n') sb.Append("\r\n");
                if (!text.Contains(Header)) { if (sb.Length > 0) sb.Append("\r\n"); sb.Append(Header).Append("\r\n"); }
                foreach (var (k, v) in missing) sb.Append(k).Append(" = ").Append(v).Append("\r\n");
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));

            var did = new List<string>();
            if (missing.Count > 0) did.Add($"added {missing.Count} Spooner telemetry line(s)");
            if (fixedKeys.Count > 0) did.Add($"switched {string.Join(" and ", fixedKeys)} back on");
            message = $"USER.cfg: {string.Join(", ", did)} (backup saved)."
                      + (GameRunning() ? " Restart Star Citizen for this to take effect." : "");
            Log.Write("[source] " + message + (missing.Count > 0 ? " Added: " + string.Join(", ", missing.Select(m => m.Key)) : ""));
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
