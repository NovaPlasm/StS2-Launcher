using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ProtoBuf;
using STS2Mobile.Steam.Multiplayer;

namespace SteamP2PProbe;

// Runs a host and a client as separate processes and relays their signals the way Steam
// would. Real networking code and real UDP, but no Steam servers and no Valve signature.
internal static class SelfTest
{
    private const uint AppId = 2868840;
    private const ulong HostId = 76561197960265729;
    private const ulong ClientId = 76561197960265730;
    private const ulong StrangerId = 76561197960265731;
    private const int BigMessage = 300_000;

    public static async Task<int> RunAsync()
    {
        int failures = 0;
        failures += await Case("connect, exchange messages, close", HostId, HostId, true);
        failures += await Case(
            "signals from a different account are ignored",
            HostId,
            StrangerId,
            false
        );
        Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
        return failures;
    }

    // stampHostAs: who the relay claims the host's signals come from.
    private static async Task<int> Case(string name, ulong host, ulong stampHostAs, bool expect)
    {
        using var hostPeer = Start("host", host, ClientId);
        using var clientPeer = Start("client", ClientId, host);
        var relays = new[]
        {
            Relay("host", hostPeer, clientPeer, stampHostAs),
            Relay("client", clientPeer, hostPeer, ClientId),
        };

        var exit = Task.WhenAll(hostPeer.WaitForExitAsync(), clientPeer.WaitForExitAsync());
        await Task.WhenAny(exit, Task.Delay(expect ? 30_000 : 8_000));
        bool finished = exit.IsCompleted;
        foreach (var p in new[] { hostPeer, clientPeer }.Where(p => !p.HasExited))
            p.Kill();
        await Task.WhenAll(relays);

        bool connected = finished && hostPeer.ExitCode == 0 && clientPeer.ExitCode == 0;
        bool dropped = relays[1].Result.Any(l => l.Contains("mismatched sender"));
        bool pass = expect ? connected : !connected && dropped;
        Console.WriteLine($"{(pass ? "PASS" : "FAIL")}: {name}");
        if (!pass)
            foreach (var line in relays.SelectMany(r => r.Result))
                Console.WriteLine($"    {line}");
        return pass ? 0 : 1;
    }

    private static Process Start(string role, ulong self, ulong peer)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            info.ArgumentList.Add(typeof(SelfTest).Assembly.Location);
        foreach (var arg in new[] { "peer", role, self.ToString(), peer.ToString() })
            info.ArgumentList.Add(arg);
        return Process.Start(info)!;
    }

    private static async Task<List<string>> Relay(string tag, Process from, Process to, ulong stamp)
    {
        var log = new List<string>();
        while (await from.StandardOutput.ReadLineAsync() is { } line)
        {
            if (!line.StartsWith("SIGNAL "))
            {
                log.Add($"[{tag}] {line}");
                continue;
            }
            try
            {
                await to.StandardInput.WriteLineAsync($"{stamp} {line[7..]}");
                await to.StandardInput.FlushAsync();
            }
            catch (IOException) { }
        }
        return log;
    }

    public static int RunPeer(string role, ulong self, ulong peer)
    {
        var channel = new ConsoleChannel();
        using var sockets = new SteamP2PSockets(self, AppId, channel);
        sockets.Log += Say;
        channel.Start();

        // Same path as a Steam-issued certificate, minus a signature that verifies.
        sockets.SetCertificate(FakeCertificate(sockets.GetPublicKey(), self), 1, new byte[64]);

        bool isHost = role == "host";
        uint conn = 0;
        var state = P2PState.None;
        sockets.StatusChanged += s =>
        {
            Say($"{s.State} peer={s.Peer} reason={s.EndReason} {s.EndDebug}");
            state = s.State;
            if (isHost && s.State == P2PState.Connecting)
            {
                conn = s.Connection;
                if (s.Peer != peer || !sockets.Accept(conn))
                    Environment.Exit(3);
            }
        };

        if (isHost)
            sockets.Listen(0);
        else
            conn = sockets.Connect(peer, 0);

        var timer = Stopwatch.StartNew();
        bool sent = false;
        while (timer.Elapsed < TimeSpan.FromSeconds(25))
        {
            sockets.Poll();
            if (conn != 0 && state == P2PState.Connected)
            {
                if (!isHost && !sent)
                {
                    sent = true;
                    sockets.Send(conn, Pattern(BigMessage), 8);
                }
                foreach (var message in sockets.Receive(conn))
                {
                    if (!message.SequenceEqual(Pattern(message.Length)))
                        return 4;
                    Say($"got {message.Length} bytes");
                    if (isHost)
                    {
                        sockets.Send(conn, Pattern(message.Length / 2), 8);
                        continue;
                    }
                    if (message.Length != BigMessage / 2)
                        return 5;
                    sockets.Close(conn, "done", linger: true);
                    for (int i = 0; i < 50; i++, Thread.Sleep(10))
                        sockets.Poll();
                    return 0;
                }
            }
            if (isHost && state == P2PState.ClosedByPeer)
            {
                sockets.Close(conn);
                return 0;
            }
            Thread.Sleep(5);
        }
        return 6;
    }

    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(i => (byte)(i * 31)).ToArray();

    private static byte[] FakeCertificate(byte[] key, ulong steamId)
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(
            stream,
            new TestCertificate
            {
                KeyType = 1,
                KeyData = key,
                Identity = $"steamid:{steamId}",
                Expiry = (uint)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
                AppIds = new[] { AppId },
            }
        );
        return stream.ToArray();
    }

    private static void Say(string line)
    {
        lock (Console.Out)
            Console.WriteLine(line);
    }

    [ProtoContract]
    private class TestCertificate
    {
        [ProtoMember(1)]
        public int KeyType { get; set; }

        [ProtoMember(2)]
        public byte[] KeyData { get; set; }

        [ProtoMember(9, DataFormat = DataFormat.FixedSize)]
        public uint Expiry { get; set; }

        [ProtoMember(10)]
        public uint[] AppIds { get; set; }

        [ProtoMember(12)]
        public string Identity { get; set; }
    }

    private class ConsoleChannel : ISignalChannel
    {
        public event Action<ulong, byte[]> Received;

        public void Send(ulong steamId, byte[] rendezvous) =>
            Say($"SIGNAL {Convert.ToBase64String(rendezvous)}");

        public void Start() =>
            new Thread(() =>
            {
                while (Console.ReadLine() is { } line)
                {
                    var parts = line.Split(' ');
                    Received?.Invoke(ulong.Parse(parts[0]), Convert.FromBase64String(parts[1]));
                }
            })
            {
                IsBackground = true,
            }.Start();
    }
}
