using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using ProtoBuf;

namespace STS2Mobile.Steam.Multiplayer;

// Carries small connection-setup messages between two Steam accounts.
public interface ISignalChannel
{
    // Called from the networking thread with locks held, so it must only queue.
    void Send(ulong steamId, byte[] rendezvous);

    event Action<ulong, byte[]> Received;
}

public enum P2PState
{
    None = 0,
    Connecting = 1,
    FindingRoute = 2,
    Connected = 3,
    ClosedByPeer = 4,
    ProblemDetected = 5,
}

public record P2PStatus(
    uint Connection,
    ulong Peer,
    P2PState State,
    int EndReason,
    string EndDebug,
    bool PeerCertVerified
);

// Peer-to-peer connections that speak the same protocol as ISteamNetworkingSockets in
// the desktop Steam client. Connections are direct (ICE) only: Steam's relay network
// needs Valve's closed-source client, so pairs of strict NATs can't connect.
//
// One instance per process. StatusChanged is raised from Poll().
public sealed class SteamP2PSockets : IDisposable
{
    // Only used to learn our own public address. No account data is sent to it.
    private const string StunServers = "stun.l.google.com:19302";

    private static SteamP2PSockets _current;

    // Held in statics so the delegates outlive every native callback.
    private static readonly GnsNative.SendSignalFn SendSignalThunk = OnSendSignal;
    private static readonly GnsNative.ConnectRequestFn ConnectRequestThunk = OnConnectRequest;
    private static readonly GnsNative.StatusChangedFn StatusChangedThunk = OnStatusChanged;

    private readonly IntPtr _sockets;
    private readonly ISignalChannel _signals;
    private readonly ConcurrentQueue<(ulong From, byte[] Data)> _inbox = new();
    private readonly List<uint> _listeners = new();
    private bool _disposed;

    public event Action<P2PStatus> StatusChanged;
    public event Action<string> Log;

    public SteamP2PSockets(ulong localSteamId, uint appId, ISignalChannel signals)
    {
        if (_current != null)
            throw new InvalidOperationException("Steam networking is already running.");

        var err = new byte[GnsNative.ErrMsgSize];
        if (!GnsNative.GameNetworkingSockets_Init(Identity(localSteamId), err))
            throw new InvalidOperationException($"Networking init failed: {Text(err, 0)}");

        GnsNative.GameNetworkingSockets_SetAppID(appId);
        _sockets = GnsNative.Sockets();
        var utils = GnsNative.Utils();
        GnsNative.SetConfig(utils, GnsNative.ConfigIceEnable, GnsNative.IceEnableAll);
        GnsNative.SetConfig(utils, GnsNative.ConfigStunServerList, StunServers);
        GnsNative.SetStatusCallback(utils, StatusChangedThunk);

        _signals = signals;
        _signals.Received += OnSignalReceived;
        _current = this;
    }

    // The Ed25519 key Steam has to sign before other players will accept us.
    public byte[] GetPublicKey()
    {
        var err = new byte[GnsNative.ErrMsgSize];
        int size = 0;
        GnsNative.GetCertificateRequest(_sockets, ref size, null, err);
        var blob = new byte[size];
        if (!GnsNative.GetCertificateRequest(_sockets, ref size, blob, err))
            throw new InvalidOperationException($"No certificate request: {Text(err, 0)}");

        using var stream = new MemoryStream(blob, 0, size);
        return Serializer.Deserialize<NetCertificateRequest>(stream).Cert.KeyData;
    }

    public void SetCertificate(byte[] certificate, ulong caKeyId, byte[] caSignature)
    {
        using var stream = new MemoryStream();
        Serializer.Serialize(
            stream,
            new NetCertificateSigned
            {
                Cert = certificate,
                CaKeyId = caKeyId,
                CaSignature = caSignature,
            }
        );
        var blob = stream.ToArray();
        var err = new byte[GnsNative.ErrMsgSize];
        if (!GnsNative.SetCertificate(_sockets, blob, blob.Length, err))
            throw new InvalidOperationException($"Certificate rejected: {Text(err, 0)}");
    }

    public void Listen(int virtualPort)
    {
        uint socket = GnsNative.Listen(_sockets, virtualPort, 0, IntPtr.Zero);
        if (socket == 0)
            throw new InvalidOperationException($"Can't listen on virtual port {virtualPort}.");
        _listeners.Add(socket);
    }

    public uint Connect(ulong peer, int virtualPort)
    {
        var signaling = GnsNative.CreateSignaling((IntPtr)(long)peer, SendSignalThunk, IntPtr.Zero);
        uint conn = GnsNative.ConnectP2P(
            _sockets,
            signaling,
            Identity(peer),
            virtualPort,
            0,
            IntPtr.Zero
        );
        if (conn == 0)
            throw new InvalidOperationException("Could not start the connection.");
        return conn;
    }

    public bool Accept(uint connection) => GnsNative.Accept(_sockets, connection) == 1;

    public void Close(uint connection, string reason = "", bool linger = false) =>
        GnsNative.Close(_sockets, connection, 0, reason, linger);

    // sendFlags are Steam's: 0 unreliable, 8 reliable.
    public bool Send(uint connection, byte[] data, int sendFlags) =>
        GnsNative.Send(_sockets, connection, data, (uint)data.Length, sendFlags, IntPtr.Zero) == 1;

    public List<byte[]> Receive(uint connection)
    {
        var result = new List<byte[]>();
        var batch = new IntPtr[32];
        int count;
        while ((count = GnsNative.Receive(_sockets, connection, batch, batch.Length)) > 0)
        {
            for (int i = 0; i < count; i++)
            {
                var data = new byte[Marshal.ReadInt32(batch[i], GnsNative.MessageSize)];
                if (data.Length > 0)
                    Marshal.Copy(
                        Marshal.ReadIntPtr(batch[i], GnsNative.MessageData),
                        data,
                        0,
                        data.Length
                    );
                GnsNative.ReleaseMessage(batch[i]);
                result.Add(data);
            }
        }
        return result;
    }

    public string Describe(uint connection)
    {
        var buffer = new byte[8192];
        return GnsNative.GetDetailedStatus(_sockets, connection, buffer, buffer.Length) == 0
            ? Text(buffer, 0)
            : "";
    }

    // Call regularly, e.g. once per frame.
    public void Poll()
    {
        while (_inbox.TryDequeue(out var signal))
        {
            // Steam tells us who really sent a signal. Steam's intermediate signing keys
            // aren't in the open-source library, so this check, not the certificate, is
            // what stops one player from posing as another.
            if (!IsFrom(signal.Data, signal.From))
            {
                Log?.Invoke("Dropped a connection signal with a mismatched sender");
                continue;
            }
            GnsNative.ReceivedSignal(
                _sockets,
                signal.Data,
                signal.Data.Length,
                (IntPtr)(long)signal.From,
                ConnectRequestThunk,
                IntPtr.Zero
            );
        }
        GnsNative.RunCallbacks(_sockets);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _signals.Received -= OnSignalReceived;
        foreach (var socket in _listeners)
            GnsNative.CloseListenSocket(_sockets, socket);
        GnsNative.GameNetworkingSockets_Kill();
        _current = null;
    }

    private void OnSignalReceived(ulong from, byte[] data) => _inbox.Enqueue((from, data));

    private static bool IsFrom(byte[] signal, ulong steamId)
    {
        try
        {
            using var stream = new MemoryStream(signal);
            var header = Serializer.Deserialize<RendezvousHeader>(stream);
            return header.FromIdentity == $"steamid:{steamId}";
        }
        catch (Exception)
        {
            return false;
        }
    }

    // Exceptions must not cross back into native code.
    private static bool OnSendSignal(IntPtr ctx, uint conn, IntPtr info, IntPtr msg, int size)
    {
        try
        {
            var data = new byte[size];
            Marshal.Copy(msg, data, 0, size);
            _current?._signals.Send((ulong)(long)ctx, data);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IntPtr OnConnectRequest(IntPtr ctx, uint conn, IntPtr identity, int port)
    {
        // Returning a signaling object only lets the request reach StatusChanged, where
        // the owner accepts or closes it. Without a listener nobody wants it.
        if (_current == null || _current._listeners.Count == 0)
            return IntPtr.Zero;
        return GnsNative.CreateSignaling(ctx, SendSignalThunk, IntPtr.Zero);
    }

    private static void OnStatusChanged(IntPtr callback)
    {
        var self = _current;
        if (self == null)
            return;
        try
        {
            uint conn = (uint)Marshal.ReadInt32(callback);
            var info = new byte[GnsNative.ConnectionInfoSize];
            if (!GnsNative.GetConnectionInfo(self._sockets, conn, info))
                return;
            int flags = BitConverter.ToInt32(info, GnsNative.InfoFlags);
            self.StatusChanged?.Invoke(
                new P2PStatus(
                    conn,
                    GnsNative.GetSteamId(info),
                    (P2PState)BitConverter.ToInt32(info, GnsNative.InfoState),
                    BitConverter.ToInt32(info, GnsNative.InfoEndReason),
                    Text(info, GnsNative.InfoEndDebug),
                    (flags & GnsNative.FlagUnauthenticated) == 0
                )
            );
        }
        catch (Exception ex)
        {
            self.Log?.Invoke($"Connection status handler failed: {ex.Message}");
        }
    }

    private static byte[] Identity(ulong steamId)
    {
        var identity = new byte[GnsNative.IdentitySize];
        GnsNative.SetSteamId(identity, steamId);
        return identity;
    }

    private static string Text(byte[] buffer, int offset)
    {
        int end = Array.IndexOf(buffer, (byte)0, offset);
        return Encoding.UTF8.GetString(buffer, offset, (end < 0 ? buffer.Length : end) - offset);
    }
}
