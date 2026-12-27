using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SpoonerRelay;

/// <summary>Runs on the game PC. Listens on the LAN, serves the log, USER.cfg and the game's gRPC port.</summary>
public sealed class Source
{
    readonly RelayConfig cfg;
    int clients;
    public Source(RelayConfig c) => cfg = c;

    string? FindLog()
    {
        foreach (var n in new[] { "Game.log", "game.log" })
        {
            var p = Path.Combine(cfg.GameDir, n);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public async Task Run(CancellationToken ct)
    {
        var l = new TcpListener(IPAddress.Any, cfg.RelayPort);
        l.Start();
        Log.Write($"[source] listening on port {cfg.RelayPort}, game dir {cfg.GameDir}");
        UpdateStatus();
        using var reg = ct.Register(() => l.Stop());
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var c = await l.AcceptTcpClientAsync(ct);
                _ = Handle(c, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    void UpdateStatus() => Status.Set($"Game PC - port {cfg.RelayPort} - {clients} connection(s)");

    async Task Handle(TcpClient c, CancellationToken ct)
    {
        var who = c.Client.RemoteEndPoint?.ToString();
        using (c)
        {
            c.NoDelay = true;
            var s = c.GetStream();
            string? ch = null;
            try { ch = await Proto.Accept(c, s, cfg.Token, ct); } catch { }
            if (ch == null) { Log.Write($"[source] rejected {who}"); return; }
            Interlocked.Increment(ref clients); UpdateStatus();
            try
            {
                switch (ch)
                {
                    case "ping": break;   // Settings > Test connection
                    case "state": await ServeState(s, ct); break;
                    case "log": await ServeLog(s, ct); break;
                    case "cfg":
                        await FileSync.Run(s, Path.Combine(cfg.GameDir, "USER.cfg"), "USER.cfg", "source", master: true, FileSync.KeepAllCfgLines, ct);
                        break;
                    case "binds":
                        await FileSync.Run(s, FileSync.ActionMapsPath(cfg.GameDir), "keybinds (actionmaps.xml)", "source", master: true, FileSync.KeybindsGuard, ct);
                        break;
                    case "attrs":
                        await FileSync.Run(s, FileSync.AttributesPath(cfg.GameDir), "game options (attributes.xml)", "source", master: true, FileSync.ReadOnlyGuard, ct);
                        break;
                    case "maps":
                        await MapsSync.Run(s, MapsSync.MappingsDir(cfg.GameDir), "source", master: true, ct);
                        break;
                    case "keys":
                        if (cfg.AcceptKeys) await KeyInjector.Serve(s, ct);
                        else Log.Write("[source] key link refused: \"Press keys sent from the Spooner PC\" is off in Settings");
                        break;
                    case "grpc":
                    case "grpc5":   // Star Citizen 5.0's own port
                        using (var g = new TcpClient { NoDelay = true })
                        {
                            await g.ConnectAsync(IPAddress.Loopback, ch == "grpc5" ? cfg.GameGrpcPort5 : cfg.GameGrpcPort, ct);
                            await Proto.Pipe(s, g.GetStream(), ct);
                        }
                        break;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { Log.Write($"[source] {ch} from {who} ended: {e.Message}"); }
            finally { Interlocked.Decrement(ref clients); UpdateStatus(); }
        }
    }

    /// <summary>Tells the Spooner PC whether Star Citizen is running here: on every change, plus a heartbeat every 2 s.</summary>
    static async Task ServeState(Stream s, CancellationToken ct)
    {
        int last = -1;
        var lastSent = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            int running = GameRunning() ? 1 : 0;
            if (running != last || DateTime.UtcNow - lastSent > TimeSpan.FromSeconds(2))
            {
                await Proto.WriteFrame(s, (byte)'S', new[] { (byte)running }, ct);
                if (running != last) Log.Write($"[source] Star Citizen {(running == 1 ? "started" : "not running")}");
                last = running; lastSent = DateTime.UtcNow;
            }
            await Task.Delay(500, ct);
        }
    }

    static bool GameRunning() => GameProcess.Running();

    async Task ServeLog(Stream s, CancellationToken ct)
    {
        // Sink tells us how much of the log it already has, and which file (creation time) it belongs to.
        var r = await Proto.ReadFrame(s, ct);
        if (r == null || r.Value.Type != (byte)'R' || r.Value.Payload.Length != 16) return;
        long sinkLen = BinaryPrimitives.ReadInt64BigEndian(r.Value.Payload);
        long sinkTicks = BinaryPrimitives.ReadInt64BigEndian(r.Value.Payload.AsSpan(8));
        var buf = new byte[64 * 1024];

        while (!ct.IsCancellationRequested)
        {
            var path = FindLog();
            if (path == null) { await Task.Delay(250, ct); continue; }
            FileStream fs;
            try { fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (IOException) { await Task.Delay(250, ct); continue; }
            using (fs)
            {
                long ticks = File.GetCreationTimeUtc(path).Ticks;
                long offset;
                if (ticks == sinkTicks && sinkLen <= fs.Length) offset = sinkLen;
                else
                {
                    var x = new byte[8];
                    BinaryPrimitives.WriteInt64BigEndian(x, ticks);
                    await Proto.WriteFrame(s, (byte)'X', x, ct);   // tell sink: new file, start over
                    offset = 0;
                    Log.Write("[source] streaming new Game.log from start");
                }
                sinkTicks = 0; sinkLen = -1; // any later reopen means the file was replaced

                // Tight tail loop: read whatever is new every 50 ms. Reading from an already-open
                // handle is cheap; the more expensive "was the log replaced?" check runs twice a second.
                var lastReplaceCheck = Environment.TickCount64;
                while (!ct.IsCancellationRequested)
                {
                    fs.Seek(offset, SeekOrigin.Begin);
                    int n = await fs.ReadAsync(buf, ct);
                    if (n > 0)
                    {
                        await Proto.WriteFrame(s, (byte)'D', buf.AsMemory(0, n), ct);
                        offset += n;
                        if (n == buf.Length) continue;   // more waiting, don't sleep
                    }
                    await Task.Delay(50, ct);
                    if (Environment.TickCount64 - lastReplaceCheck < 500) continue;
                    lastReplaceCheck = Environment.TickCount64;
                    // Game starts a new log each session (old one moves to logbackups). Detect and reopen.
                    var now = FindLog();
                    if (now == null || File.GetCreationTimeUtc(now).Ticks != ticks || fs.Length < offset) break;
                }
            }
        }
    }
}
