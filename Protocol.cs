using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SpoonerRelay;

public static class Proto
{
    public const string Magic = "SPOONER-RELAY/1";
    public const int MaxFrame = 4 * 1024 * 1024;

    public static async Task<bool> ReadExact(Stream s, byte[] buf, int n, CancellationToken ct)
    {
        int got = 0;
        while (got < n)
        {
            int r = await s.ReadAsync(buf.AsMemory(got, n - got), ct);
            if (r == 0) return false;
            got += r;
        }
        return true;
    }

    public static async Task<string?> ReadLine(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (sb.Length < 300)
        {
            if (!await ReadExact(s, one, 1, ct)) return null;
            if (one[0] == (byte)'\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)one[0]);
        }
        return null;
    }

    public static Task WriteLine(Stream s, string line, CancellationToken ct) =>
        s.WriteAsync(Encoding.ASCII.GetBytes(line + "\n"), ct).AsTask();

    public static async Task WriteFrame(Stream s, byte type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var h = new byte[5];
        h[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(1), payload.Length);
        await s.WriteAsync(h, ct);
        if (payload.Length > 0) await s.WriteAsync(payload, ct);
        await s.FlushAsync(ct);
    }

    public static async Task<(byte Type, byte[] Payload)?> ReadFrame(Stream s, CancellationToken ct)
    {
        var h = new byte[5];
        if (!await ReadExact(s, h, 5, ct)) return null;
        int len = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1));
        if (len < 0 || len > MaxFrame) throw new InvalidDataException("bad frame length");
        var p = new byte[len];
        if (len > 0 && !await ReadExact(s, p, len, ct)) return null;
        return (h[0], p);
    }

    /// <summary>Client side: connect, authenticate, select a channel. Returns null on failure.</summary>
    public static async Task<(TcpClient C, NetworkStream S)?> Connect(string host, int port, string token, string channel, CancellationToken ct)
    {
        var c = new TcpClient { NoDelay = true };
        try
        {
            using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
            to.CancelAfter(TimeSpan.FromSeconds(6));
            await c.ConnectAsync(host, port, to.Token);
            var s = c.GetStream();
            await WriteLine(s, Magic, to.Token);
            await WriteLine(s, "TOKEN " + token, to.Token);
            await WriteLine(s, "CHAN " + channel, to.Token);
            var reply = await ReadLine(s, to.Token);
            if (reply != "OK") { c.Dispose(); return null; }
            return (c, s);
        }
        catch { c.Dispose(); return null; }
    }

    /// <summary>Server side: validate LAN origin, magic, token. Returns channel name or null.</summary>
    public static async Task<string?> Accept(TcpClient c, NetworkStream s, string token, CancellationToken ct)
    {
        if (c.Client.RemoteEndPoint is not IPEndPoint ep || !IsLan(ep.Address)) return null;
        using var to = CancellationTokenSource.CreateLinkedTokenSource(ct);
        to.CancelAfter(TimeSpan.FromSeconds(5));
        if (await ReadLine(s, to.Token) != Magic) return null;
        var t = await ReadLine(s, to.Token);
        var ch = await ReadLine(s, to.Token);
        if (t == null || ch == null || !t.StartsWith("TOKEN ") || !ch.StartsWith("CHAN ")) return null;
        var got = Encoding.UTF8.GetBytes(t[6..]);
        var want = Encoding.UTF8.GetBytes(token);
        if (got.Length != want.Length || !CryptographicOperations.FixedTimeEquals(got, want)) return null;
        await WriteLine(s, "OK", to.Token);
        return ch[5..];
    }

    public static bool IsLan(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
            return a.IsIPv6LinkLocal || (a.GetAddressBytes()[0] & 0xFE) == 0xFC;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    public static async Task Pipe(Stream a, Stream b, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t1 = a.CopyToAsync(b, 81920, cts.Token);
        var t2 = b.CopyToAsync(a, 81920, cts.Token);
        await Task.WhenAny(t1, t2);
        cts.Cancel();
        try { await Task.WhenAll(t1, t2); } catch { }
    }
}
