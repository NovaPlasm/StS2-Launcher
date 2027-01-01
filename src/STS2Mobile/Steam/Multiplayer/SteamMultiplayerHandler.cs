using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.Internal;

namespace STS2Mobile.Steam.Multiplayer;

public record FriendLobby(ulong FriendId, string FriendName, ulong LobbyId);

// The Steam-server side of multiplayer: which friends are in a lobby, and relaying
// connection signals. Add to a SteamClient before it connects.
public sealed class SteamMultiplayerHandler : ClientMsgHandler, ISignalChannel
{
    private readonly uint _appId;
    private readonly BlockingCollection<(ulong To, byte[] Data)> _outbox = new();
    private readonly ConcurrentDictionary<ulong, FriendLobby> _lobbies = new();

    public event Action<ulong, byte[]> Received;

    public SteamMultiplayerHandler(uint appId)
    {
        _appId = appId;
        Task.Factory.StartNew(SendLoop, TaskCreationOptions.LongRunning);
    }

    public IReadOnlyList<FriendLobby> FriendLobbies => _lobbies.Values.ToList();

    // Shows the account as in-game, as the desktop client does before any networking.
    public void SetPlaying(bool playing)
    {
        var msg = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        if (playing)
            msg.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = _appId });
        Client.Send(msg);
    }

    public void Send(ulong steamId, byte[] rendezvous) => _outbox.Add((steamId, rendezvous));

    public void Stop() => _outbox.CompleteAdding();

    public override void HandleMsg(IPacketMsg packet)
    {
        switch (packet.MsgType)
        {
            case EMsg.ClientP2PConnectionInfo:
            {
                var body = new ClientMsgProtobuf<CMsgClientP2PConnectionInfo>(packet).Body;
                if (body.app_id == _appId && body.rendezvous?.Length > 0)
                    Received?.Invoke(body.steam_id_src, body.rendezvous);
                break;
            }
            case EMsg.ClientPersonaState:
            {
                var body = new ClientMsgProtobuf<CMsgClientPersonaState>(packet).Body;
                // Updates can be partial: a missing lobby only means "left" when the
                // update carries game details.
                bool hasGame = ((EClientPersonaStateFlag)body.status_flags).HasFlag(
                    EClientPersonaStateFlag.GameExtraInfo
                );
                foreach (var f in body.friends)
                {
                    if (f.game_played_app_id == _appId && f.game_lobby_id != 0)
                        _lobbies[f.friendid] = new(f.friendid, f.player_name, f.game_lobby_id);
                    else if (hasGame)
                        _lobbies.TryRemove(f.friendid, out _);
                }
                break;
            }
        }
    }

    private void SendLoop()
    {
        foreach (var (to, data) in _outbox.GetConsumingEnumerable())
        {
            var msg = new ClientMsgProtobuf<CMsgClientP2PConnectionInfo>(
                EMsg.ClientP2PConnectionInfo
            );
            msg.Body.steam_id_src = Client.SteamID;
            msg.Body.steam_id_dest = to;
            msg.Body.app_id = _appId;
            msg.Body.rendezvous = data;
            // Signals are best-effort: the protocol resends them.
            Client.Send(msg);
        }
    }
}
