using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using SteamKit2;
using SteamKit2.Authentication;
using STS2Mobile.Steam.Multiplayer;

namespace SteamP2PProbe;

// Signs in, joins a friend's Slay the Spire 2 lobby and tries to open a direct
// connection to the host. It never speaks the game's own protocol.
internal static class JoinTest
{
    private const uint AppId = 2868840;

    // ISteamNetworkingSockets games normally listen on 0. ISteamNetworkingMessages always
    // uses the second one.
    private static readonly int[] VirtualPorts = { 0, 0x7fffffff };
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(25);

    public static async Task<int> RunAsync()
    {
        var client = new SteamClient(
            SteamConfiguration.Create(b => b.WithProtocolTypes(ProtocolTypes.WebSocket))
        );
        var steam = new SteamMultiplayerHandler(AppId);
        client.AddHandler(steam);

        var callbacks = new CallbackManager(client);
        var connected = new TaskCompletionSource();
        var loggedOn = new TaskCompletionSource<EResult>();
        callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult());
        callbacks.Subscribe<SteamUser.LoggedOnCallback>(cb => loggedOn.TrySetResult(cb.Result));
        callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            connected.TrySetException(new Exception("Could not reach Steam."));
            loggedOn.TrySetException(new Exception("Steam closed the connection."));
        });

        bool running = true;
        var pump = new Thread(() =>
        {
            while (running)
                callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(200));
        })
        {
            IsBackground = true,
        };
        pump.Start();

        try
        {
            client.Connect();
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(20));

            await SignInAsync(client);
            var result = await loggedOn.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (result != EResult.OK)
                throw new Exception($"Steam sign-in failed: {result}");
            Console.WriteLine("Signed in.");

            client.GetHandler<SteamFriends>().SetPersonaState(EPersonaState.Online);
            steam.SetPlaying(true);
            return await ConnectToFriendAsync(client, steam) ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAILED: {ex.Message}");
            return 1;
        }
        finally
        {
            if (client.IsConnected)
            {
                steam.SetPlaying(false);
                client.GetHandler<SteamUser>().LogOff();
                await Task.Delay(500);
            }
            running = false;
            steam.Stop();
            client.Disconnect();
        }
    }

    // QR sign-in, so this tool never sees a password. The token is kept in memory only.
    private static async Task SignInAsync(SteamClient client)
    {
        var session = await client.Authentication.BeginAuthSessionViaQRAsync(
            new AuthSessionDetails { DeviceFriendlyName = "StS2 Launcher P2P probe" }
        );
        session.ChallengeURLChanged = () => ShowQr(session.ChallengeURL);
        ShowQr(session.ChallengeURL);

        var token = await session.PollingWaitForResultAsync();
        client
            .GetHandler<SteamUser>()
            .LogOn(
                new SteamUser.LogOnDetails
                {
                    Username = token.AccountName,
                    AccessToken = token.RefreshToken,
                    // Lets this run while the same account is signed in elsewhere.
                    LoginID = (uint)Random.Shared.Next(1, int.MaxValue),
                }
            );
    }

    private static void ShowQr(string url)
    {
        using var data = new QRCodeGenerator().CreateQrCode(url, QRCodeGenerator.ECCLevel.L);
        Console.WriteLine("\nScan with the Steam app on your phone (Steam Guard > QR code):\n");
        Console.WriteLine(new AsciiQRCode(data).GetGraphic(1));
    }

    private static async Task<bool> ConnectToFriendAsync(
        SteamClient client,
        SteamMultiplayerHandler steam
    )
    {
        using var sockets = new SteamP2PSockets(client.SteamID, AppId, steam);
        sockets.Log += Console.WriteLine;

        Console.WriteLine("Asking Steam for a networking certificate...");
        var cert = await client
            .GetHandler<SteamNetworking>()
            .RequestNetworkingCertificate(AppId, sockets.GetPublicKey());
        sockets.SetCertificate(cert.Certificate, cert.CAKeyID, cert.CASignature);
        Console.WriteLine("STEP 1 OK: Steam issued a certificate.");

        var friend = await PickLobbyAsync(steam);
        var matchmaking = client.GetHandler<SteamMatchmaking>();
        var joined = await matchmaking.JoinLobby(AppId, friend.LobbyId);
        if (joined.ChatRoomEnterResponse != EChatRoomEnterResponse.Success)
            throw new Exception($"Steam refused the lobby: {joined.ChatRoomEnterResponse}");

        try
        {
            ulong host = joined.Lobby?.OwnerSteamID?.ConvertToUInt64() ?? 0;
            if (host == 0)
                host = friend.FriendId;
            Console.WriteLine("STEP 2 OK: joined the lobby. Lobby data:");
            foreach (var (key, value) in joined.Lobby?.Metadata ?? new Dictionary<string, string>())
                Console.WriteLine($"  {key} = {value}");

            foreach (int port in VirtualPorts)
            {
                if (await TryConnectAsync(sockets, host, port))
                {
                    Console.WriteLine($"STEP 3 OK: connected to the host on virtual port {port}.");
                    return true;
                }
            }
            Console.WriteLine("STEP 3 FAILED: the host never accepted a direct connection.");
            return false;
        }
        finally
        {
            await matchmaking.LeaveLobby(AppId, friend.LobbyId);
        }
    }

    private static async Task<FriendLobby> PickLobbyAsync(SteamMultiplayerHandler steam)
    {
        Console.WriteLine("Waiting for a friend to host a Slay the Spire 2 lobby...");
        var wait = Stopwatch.StartNew();
        while (steam.FriendLobbies.Count == 0)
        {
            if (wait.Elapsed > TimeSpan.FromMinutes(5))
                throw new Exception("No friend opened a lobby within 5 minutes.");
            await Task.Delay(500);
        }

        var lobbies = steam.FriendLobbies;
        if (lobbies.Count == 1)
            return lobbies[0];
        for (int i = 0; i < lobbies.Count; i++)
            Console.WriteLine($"  {i + 1}. {lobbies[i].FriendName}");
        while (true)
        {
            Console.Write("Join which one? ");
            if (int.TryParse(Console.ReadLine(), out int n) && n >= 1 && n <= lobbies.Count)
                return lobbies[n - 1];
        }
    }

    private static async Task<bool> TryConnectAsync(SteamP2PSockets sockets, ulong host, int port)
    {
        Console.WriteLine($"Connecting to the host on virtual port {port}...");
        var last = P2PState.None;
        void OnStatus(P2PStatus s)
        {
            last = s.State;
            Console.WriteLine(
                $"  {s.State} {(s.EndReason == 0 ? "" : $"{s.EndReason} {s.EndDebug}")}"
            );
        }

        sockets.StatusChanged += OnStatus;
        uint conn = sockets.Connect(host, port);
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < ConnectTimeout)
            {
                sockets.Poll();
                if (last == P2PState.Connected)
                    return true;
                if (last is P2PState.ClosedByPeer or P2PState.ProblemDetected)
                    return false;
                await Task.Delay(15);
            }
            return false;
        }
        finally
        {
            // Names the route and any error, but also IP addresses, so drop those lines.
            foreach (
                var line in sockets
                    .Describe(conn)
                    .Split('\n')
                    .Where(l =>
                        !System.Text.RegularExpressions.Regex.IsMatch(l, @"\d+\.\d+\.\d+\.\d+")
                    )
            )
                Console.WriteLine($"    {line}");
            sockets.Close(conn, "probe finished");
            sockets.Poll();
            sockets.StatusChanged -= OnStatus;
        }
    }
}
