using System.Security.Cryptography;
using System.Text.Json;

namespace SpoonerRelay;

public sealed class RelayConfig
{
    public string Mode { get; set; } = "source";          // "source" = game PC, "sink" = Spooner PC
    public string Token { get; set; } = "";               // shared secret, must match on both PCs
    public int RelayPort { get; set; } = 50600;           // source listens here, sink connects here
    // source (game PC) settings
    public string GameDir { get; set; } = @"D:\RSI\StarCitizen\LIVE";
    public int GameGrpcPort { get; set; } = 50051;        // the game's local gRPC port (4.x / old USER.cfg port lines)
    public int GameGrpcPort5 { get; set; } = 2942;        // Star Citizen 5.0's own telemetry port
    public bool EnsureTelemetryLines { get; set; } = true; // add Spooner's lines to USER.cfg if missing
    public bool AcceptKeys { get; set; } = true;           // press keys sent from the Spooner PC (only into Star Citizen)
    // sink (Spooner PC) settings
    public string RemoteHost { get; set; } = "";          // IP or name of the game PC
    public string MirrorDir { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SpoonerMirror", "LIVE");
    public int LocalGrpcPort { get; set; } = 50051;       // Spooner connects to 127.0.0.1:this
    public int LocalGrpcPort5 { get; set; } = 2942;       // ...and this one (Spooner 0.2+ tries both)
    public bool StandIn { get; set; } = true;             // run a stand-in StarCitizen.exe while the game runs on the game PC

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpoonerRelay");
    public static string FilePath => Path.Combine(Dir, "relay.json");
    static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static RelayConfig Load(out bool created)
    {
        Directory.CreateDirectory(Dir);
        created = false;
        if (!File.Exists(FilePath))
        {
            var c = new RelayConfig { Token = NewToken() };
            c.GameDir = DetectScDir() ?? c.GameDir;
            created = true;
            return c;   // not saved until the user confirms the Settings window
        }
        return JsonSerializer.Deserialize<RelayConfig>(File.ReadAllText(FilePath)) ?? new RelayConfig();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Opts));
    }

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>True if the folder looks like a Star Citizen channel folder (LIVE, PTU, ...).</summary>
    public static bool LooksLikeScDir(string dir) =>
        Directory.Exists(dir) && (
            File.Exists(Path.Combine(dir, "Bin64", "StarCitizen.exe")) ||
            File.Exists(Path.Combine(dir, "Data.p4k")) ||
            File.Exists(Path.Combine(dir, "Game.log")) || File.Exists(Path.Combine(dir, "game.log")));

    /// <summary>Checks the usual install locations on every fixed drive.</summary>
    public static string? DetectScDir()
    {
        var rels = new[] { @"RSI\StarCitizen\LIVE", @"Roberts Space Industries\StarCitizen\LIVE",
                           @"Program Files\Roberts Space Industries\StarCitizen\LIVE", @"Games\StarCitizen\LIVE",
                           @"StarCitizen\LIVE" };
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            foreach (var r in rels)
            {
                var p = Path.Combine(d.RootDirectory.FullName, r);
                if (LooksLikeScDir(p)) return p;
            }
        }
        return null;
    }

    public string? Validate()
    {
        if (Mode != "source" && Mode != "sink") return "Mode must be \"source\" or \"sink\".";
        if (Token.Length < 16) return "Token must be at least 16 characters (use the same one on both PCs).";
        if (Mode == "source" && !Directory.Exists(GameDir)) return $"Star Citizen folder not found: {GameDir}";
        if (Mode == "sink" && string.IsNullOrWhiteSpace(RemoteHost)) return "RemoteHost is empty (set it to the game PC's IP).";
        return null;
    }
}

public static class Log
{
    static readonly object L = new();
    static readonly string P = Path.Combine(RelayConfig.Dir, "relay.log");
    public static string Path_ => P;
    public static void Init()
    {
        try { Directory.CreateDirectory(RelayConfig.Dir); if (File.Exists(P) && new FileInfo(P).Length > 2_000_000) File.Delete(P); } catch { }
    }
    public static void Write(string m)
    {
        lock (L) { try { File.AppendAllText(P, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {m}{Environment.NewLine}"); } catch { } }
    }
}

public static class Status
{
    public static string Text { get; private set; } = "Starting...";
    public static event Action? Changed;
    public static void Set(string t) { Text = t; Changed?.Invoke(); }
}
