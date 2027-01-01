using System;
using System.Runtime.InteropServices;

namespace STS2Mobile.Steam.Multiplayer;

// P/Invoke surface for Valve's open-source GameNetworkingSockets, built with
// tools/SteamP2PProbe/gns-steam.patch. Struct fields are read by offset; the offsets
// were checked against the C++ headers and don't depend on the callback packing.
internal static class GnsNative
{
    private const string Lib = "GameNetworkingSockets";

    public const int IdentitySize = 136;
    public const int ConnectionInfoSize = 696;
    public const int InfoState = 176;
    public const int InfoEndReason = 180;
    public const int InfoEndDebug = 184;
    public const int InfoDescription = 312;
    public const int InfoFlags = 440;
    public const int MessageData = 0;
    public const int MessageSize = 8;
    public const int ErrMsgSize = 1024;

    public const int FlagUnauthenticated = 1;

    public const int ConfigStunServerList = 103;
    public const int ConfigIceEnable = 104;
    public const int IceEnableAll = 0x7fffffff;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    public delegate bool SendSignalFn(IntPtr ctx, uint conn, IntPtr info, IntPtr msg, int size);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate IntPtr ConnectRequestFn(IntPtr ctx, uint conn, IntPtr identity, int port);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void StatusChangedFn(IntPtr callback);

    [DllImport(Lib)]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool GameNetworkingSockets_Init(byte[] identity, byte[] errMsg);

    [DllImport(Lib)]
    public static extern void GameNetworkingSockets_Kill();

    [DllImport(Lib)]
    public static extern void GameNetworkingSockets_SetAppID(uint appId);

    [DllImport(Lib, EntryPoint = "SteamAPI_SteamNetworkingSockets_v009")]
    public static extern IntPtr Sockets();

    [DllImport(Lib, EntryPoint = "SteamAPI_SteamNetworkingUtils_v003")]
    public static extern IntPtr Utils();

    [DllImport(Lib, EntryPoint = "SteamAPI_SteamNetworkingIdentity_SetSteamID64")]
    public static extern void SetSteamId(byte[] identity, ulong steamId);

    [DllImport(Lib, EntryPoint = "SteamAPI_SteamNetworkingIdentity_GetSteamID64")]
    public static extern ulong GetSteamId(byte[] identity);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_GetCertificateRequest")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool GetCertificateRequest(
        IntPtr self,
        ref int size,
        byte[] blob,
        byte[] errMsg
    );

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_SetCertificate")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SetCertificate(IntPtr self, byte[] cert, int size, byte[] errMsg);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CreateCustomSignaling")]
    public static extern IntPtr CreateSignaling(IntPtr ctx, SendSignalFn send, IntPtr release);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_ConnectP2PCustomSignaling")]
    public static extern uint ConnectP2P(
        IntPtr self,
        IntPtr signaling,
        byte[] peer,
        int port,
        int optionCount,
        IntPtr options
    );

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_ReceivedP2PCustomSignal2")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool ReceivedSignal(
        IntPtr self,
        byte[] msg,
        int size,
        IntPtr ctx,
        ConnectRequestFn onConnect,
        IntPtr onReject
    );

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CreateListenSocketP2P")]
    public static extern uint Listen(IntPtr self, int port, int optionCount, IntPtr options);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CloseListenSocket")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool CloseListenSocket(IntPtr self, uint socket);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_AcceptConnection")]
    public static extern int Accept(IntPtr self, uint conn);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_CloseConnection")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool Close(
        IntPtr self,
        uint conn,
        int reason,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string debug,
        [MarshalAs(UnmanagedType.I1)] bool linger
    );

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_SendMessageToConnection")]
    public static extern int Send(
        IntPtr self,
        uint conn,
        byte[] data,
        uint size,
        int flags,
        IntPtr messageNumber
    );

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_ReceiveMessagesOnConnection")]
    public static extern int Receive(IntPtr self, uint conn, IntPtr[] messages, int max);

    [DllImport(Lib, EntryPoint = "SteamAPI_SteamNetworkingMessage_t_Release")]
    public static extern void ReleaseMessage(IntPtr message);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_GetConnectionInfo")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool GetConnectionInfo(IntPtr self, uint conn, byte[] info);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_GetDetailedConnectionStatus")]
    public static extern int GetDetailedStatus(IntPtr self, uint conn, byte[] buffer, int size);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingSockets_RunCallbacks")]
    public static extern void RunCallbacks(IntPtr self);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueInt32")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SetConfig(IntPtr self, int key, int value);

    [DllImport(Lib, EntryPoint = "SteamAPI_ISteamNetworkingUtils_SetGlobalConfigValueString")]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SetConfig(
        IntPtr self,
        int key,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value
    );

    [DllImport(
        Lib,
        EntryPoint = "SteamAPI_ISteamNetworkingUtils_SetGlobalCallback_SteamNetConnectionStatusChanged"
    )]
    [return: MarshalAs(UnmanagedType.I1)]
    public static extern bool SetStatusCallback(IntPtr self, StatusChangedFn callback);
}
