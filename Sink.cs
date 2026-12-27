using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace SpoonerRelay;

/// <summary>Runs on the Spooner PC. Keeps a live mirror folder and exposes the game's gRPC on 127.0.0.1.</summary>
public sealed class Sink
{
    readonly RelayConfig cfg;
    volatile bool logUp, cfgUp, bindsUp, mapsUp, attrsUp, keysUp, stateUp, gameRunning;
    int keysSent;
    int grpcConns;
    public Sink(RelayConfig c) => cfg = c;

    string MirrorLog => Path.Combine(cfg.MirrorDir, "Game.log");
    static string TicksFile => Path.Combine(RelayConfig.Dir, "mirror-log.ticks");

    void UpdateStatus() => Status.Set(
        $"Spooner PC -> {cfg.RemoteHost} | game {(!stateUp ? "?" : gameRunning ? "running" : "off")} | log {(logUp ? "live" : "down")} | cfg {(cfgUp ? "synced" : "down")} | binds {(bindsUp ? "synced" : "down")} | profiles {(mapsUp ? "synced" : "down")} | options {(attrsUp ? "synced" : "down")} | keys {(keysUp ? keysSent.ToString() : "down")} | gRPC {grpcConns}");

    public Task Run(CancellationToken ct)
    {
        Directory.CreateDirectory(cfg.MirrorDir);
        EnsurePlaceholders();
        Log.Write($"[sink] mirroring to {cfg.MirrorDir}, peer {cfg.RemoteHost}:{cfg.RelayPort}");
        UpdateStatus();
        StandIn.Init(cfg.MirrorDir);
        if (cfg.StandIn) _ = Task.Run(StandIn.Prepare, ct);   // may copy ~150 MB if the mirror is on another drive
        ct.Register(StandIn.Stop);
        return Task.WhenAll(
            Reconnect("state", StateLoop, v => { stateUp = v; if (!v) { gameRunning = false; StandIn.Stop(); } }, ct),
            Reconnect("log", LogLoop, v => logUp = v, ct),
            Reconnect("cfg", (s, t) => FileSync.Run(s, Path.Combine(cfg.MirrorDir, "USER.cfg"), "USER.cfg", "sink", master: false, null, t), v => cfgUp = v, ct),
            Reconnect("binds", (s, t) => FileSync.Run(s, FileSync.ActionMapsPath(cfg.MirrorDir), "keybinds (actionmaps.xml)", "sink", master: false, null, t), v => bindsUp = v, ct),
            Reconnect("attrs", (s, t) => FileSync.Run(s, FileSync.AttributesPath(cfg.MirrorDir), "game options (attributes.xml)", "sink", master: false, null, t), v => attrsUp = v, ct),
            Reconnect("maps", (s, t) => MapsSync.Run(s, MapsSync.MappingsDir(cfg.MirrorDir), "sink", master: false, t), v => mapsUp = v, ct),
            Reconnect("keys", (s, t) => KeyPipe.Forward(s, n => { keysSent = n; UpdateStatus(); }, t), v => keysUp = v, ct),
            KeyPipe.Run(ct),
            GrpcListener(cfg.LocalGrpcPort, "grpc", ct),
            GrpcListener(cfg.LocalGrpcPort5, "grpc5", ct));
    }

    /// <summary>
    /// Spooner only accepts a game folder if it contains Bin64\StarCitizen.exe (dash_server check_root).
    /// The mirror has no game in it, so leave an empty 0-byte placeholder there. It is never run.
    /// </summary>
    void EnsurePlaceholders()
    {
        try
        {
            var bin = Path.Combine(cfg.MirrorDir, "Bin64");
            Directory.CreateDirectory(bin);
            var exe = Path.Combine(bin, "StarCitizen.exe");
            // With the stand-in on, StandIn.Prepare replaces this with the real stand-in exe.
            if (!File.Exists(exe)) { File.WriteAllBytes(exe, Array.Empty<byte>()); Log.Write("[sink] created placeholder " + exe); }
            if (!File.Exists(MirrorLog)) File.WriteAllBytes(MirrorLog, Array.Empty<byte>());
        }
        catch (Exception e) { Log.Write("[sink] couldn't create placeholders: " + e.Message); }
    }

    async Task Reconnect(string ch, Func<Stream, CancellationToken, Task> body, Action<bool> up, CancellationToken ct)
    {
        int delay = 1000;
        while (!ct.IsCancellationRequested)
        {
            var conn = await Proto.Connect(cfg.RemoteHost, cfg.RelayPort, cfg.Token, ch, ct);
            if (conn != null)
            {
                delay = 1000;
                up(true); UpdateStatus();
                using (conn.Value.C)
                {
                    try { await body(conn.Value.S, ct); }
                    catch (Exception e) when (e is not OperationCanceledException) { Log.Write($"[sink] {ch}: {e.Message}"); }
                }
                up(false); UpdateStatus();
            }
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
            delay = Math.Min(delay * 2, 15000);
        }
    }

    /// <summary>Game PC says whether Star Citizen is running; mirror that with the stand-in process.</summary>
    async Task StateLoop(Stream s, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
            to.CancelAfter(TimeSpan.FromSeconds(8));      // heartbeat every 2 s; silence means the link is dead
            (byte Type, byte[] Payload)? f;
            try { f = await Proto.ReadFrame(s, to.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return; }
            if (f == null) return;
            if (f.Value.Type != (byte)'S' || f.Value.Payload.Length != 1) continue;
            bool running = f.Value.Payload[0] == 1;
            if (running != gameRunning)
            {
                gameRunning = running;
                Log.Write($"[sink] game PC says Star Citizen is {(running ? "running" : "not running")}");
                UpdateStatus();
            }
            if (cfg.StandIn) StandIn.Set(running);
        }
    }

    async Task LogLoop(Stream s, CancellationToken ct)
    {
        long ticks = 0;
        try { ticks = long.Parse(File.ReadAllText(TicksFile)); } catch { }
        using var fs = new FileStream(MirrorLog, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(0, SeekOrigin.End);
        var r = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(r, fs.Length);
        BinaryPrimitives.WriteInt64BigEndian(r.AsSpan(8), ticks);
        await Proto.WriteFrame(s, (byte)'R', r, ct);

        while (!ct.IsCancellationRequested)
        {
            var f = await Proto.ReadFrame(s, ct);
            if (f == null) return;
            switch ((char)f.Value.Type)
            {
                case 'X':
                    fs.SetLength(0); fs.Seek(0, SeekOrigin.Begin); fs.Flush();
                    File.WriteAllText(TicksFile, BinaryPrimitives.ReadInt64BigEndian(f.Value.Payload).ToString());
                    Log.Write("[sink] new game session, mirror log reset");
                    break;
                case 'D':
                    await fs.WriteAsync(f.Value.Payload, ct);
                    await fs.FlushAsync(ct);
                    break;
            }
        }
    }

    async Task GrpcListener(int port, string channel, CancellationToken ct)
    {
        var l = new TcpListener(IPAddress.Loopback, port);
        try { l.Start(); }
        catch (SocketException e) { Log.Write($"[sink] cannot listen on 127.0.0.1:{port}: {e.Message}"); return; }
        using var reg = ct.Register(() => l.Stop());
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var c = await l.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        c.NoDelay = true;
                        var up = await Proto.Connect(cfg.RemoteHost, cfg.RelayPort, cfg.Token, channel, ct);
                        if (up == null) return;
                        Interlocked.Increment(ref grpcConns); UpdateStatus();
                        using (up.Value.C) { try { await Proto.Pipe(c.GetStream(), up.Value.S, ct); } catch { } }
                        Interlocked.Decrement(ref grpcConns); UpdateStatus();
                    }
                }, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }
}
