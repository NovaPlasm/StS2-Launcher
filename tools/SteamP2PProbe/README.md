# Steam P2P probe

Checks whether the launcher can join an ordinary Steam player without LAN. It signs in to Steam, joins a friend's Slay the Spire 2 lobby and opens a direct connection to the host, using the code in `src/STS2Mobile/Steam/Multiplayer`. That code is not connected to the game yet.

## Run it

You need an x64 Linux machine (WSL on Windows works), a Steam account that owns the game, and a friend on another account.

1. On the host's Steam Deck or PC, set **Steam > Settings > In-Game > Steam Networking** to **Friends Only**. [Steam's default](https://support.steampowered.com/kb/9929-UAFN-9329) usually keeps the IP address private, which rules out a direct connection.
2. Your friend hosts a multiplayer game, without `--fastmp`.
3. Run `./SteamP2PProbe join` and scan the QR code with the Steam mobile app.

The probe shows you as online and playing for as long as it runs. It doesn't ask for your password, and it forgets the sign-in when it exits.

| Result | Meaning |
|---|---|
| `STEP 1 OK` | Steam issued a networking certificate |
| `STEP 2 OK` | Joined the lobby. The lobby data printed here is needed to finish the game side |
| `STEP 3 OK` | The host accepted a direct connection, so Steam multiplayer is possible |
| `STEP 3 FAILED` | No direct route. The host's Steam may be relay-only, a router may block it, or the game may listen on another port |

If step 3 passes, try again with the host's setting back on **Default** to see whether players will need to change it.

## Build it

```bash
sudo apt-get install git cmake ninja-build g++ libssl-dev libprotobuf-dev protobuf-compiler
./build-native.sh
dotnet publish -c Release -r linux-x64 --self-contained -o bin/publish
bin/publish/SteamP2PProbe selftest
```

`selftest` connects two local processes through a stand-in for Steam's servers. It doesn't contact Steam.

## Limits

- Connections are direct only. Steam's relay network needs Valve's closed-source client, so some pairs of networks won't connect.
- Connecting directly means you and the host see each other's IP address. Google's public STUN server sees yours too, but no account data.
- `gns-steam.patch` is the only change to Valve's library: it sets the app ID and accepts a certificate signed by a Steam key the open-source build doesn't know.
