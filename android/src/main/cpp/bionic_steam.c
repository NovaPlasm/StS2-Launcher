// Bootstrap ABI: mvscottdev/steamclient-android, native/{steamhost.c,steamapi.cpp,
// steamclient_20260709.h}. Only for Valve's steam-androidarm64-20260709 build.
#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif
#include "bionic_steam.h"

#include <arpa/inet.h>
#include <dlfcn.h>
#include <jni.h>
#include <limits.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <time.h>
#include <unistd.h>

static const uint32_t app_id = 2868840;

enum {
    OFF = 0, STARTING = 1, READY = 2,
    RUNTIME_FAILED = -1, LOGIN_FAILED = -2, PIPE_FAILED = -3,
    NOT_AUTHORIZED = -4, DISCONNECTED = -5, STOPPED = -6,
    // Refinements of PIPE_FAILED, shown by the compatibility pack. Java sees PIPE_FAILED.
    ENGINE_FAILED = -31, GLOBAL_USER_FAILED = -32, ENGINE_API_FAILED = -33,
    GAME_PIPE_FAILED = -34, ATTACH_FAILED = -35, GAME_CLIENT_FAILED = -36, GAME_API_FAILED = -37,
    // Refines LOGIN_FAILED: minus the EResult, or the bare value if Steam never answered. Java sees LOGIN_FAILED.
    LOGIN_RESULT = -200,
};

// One session per Godot process. Terminal states cannot be overwritten, even by
// a late nativeStart, a successful login or a bind in flight when nativeStop ran.
static atomic_int status = OFF;
static atomic_bool online = true;
static SteamGamePipe game;

__attribute__((visibility("default"))) int sts2_steam_status(void) {
    return atomic_load(&status);
}

bool sts2_steam_online(void) {
    return atomic_load(&online);
}

static bool advance(int from, int to) {
    return atomic_compare_exchange_strong(&status, &from, to);
}

static void finish(int reason) {
    int current = sts2_steam_status();
    while (current >= OFF && !atomic_compare_exchange_weak(&status, &current, reason)) {
        // A nonterminal transition may have raced the stop request.
    }
}

// JNI transfer, owned by the worker once pthread_create succeeds. Kept until the session ends, to reconnect.
typedef struct {
    uint64_t steam_id;
    char *account;
    char *token;
    size_t credential_bytes;
    char lib_dir[];
} Launch;

static void discard_launch(Launch *launch) {
    volatile char *bytes = launch->account;
    for (size_t i = 0; i < launch->credential_bytes; ++i) bytes[i] = 0;
    free(launch);
}

typedef struct {
    void *(*create_interface)(const char *, int *);
    int32_t (*create_pipe)(void);
    int32_t (*connect_user)(int32_t);
    int32_t pipe;
    void *user;
    void *friends;
    void *apps;
    bool connected;
    bool cached;         // This login uses the session that the client saved.
    bool cache_refused;  // Use the launcher's token instead.
    bool dropped;  // An established connection was lost, even if it is already back.
    int32_t login_result;  // Last EResult while not connected.
    int64_t last_event;    // Last connection failure, in awake_ms.
    bool login_ended;      // Steam stopped trying. It also reports attempts it is still retrying.
} Host;

// AArch64 C++ ABI: explicit this, CSteamID passed/returned as one 64-bit word.
#define METHOD(obj, index, type) ((type)(*(void ***)(obj))[index])
typedef void *(*EngineGetter)(void *, int32_t, int32_t);
typedef void *(*SteamGetter)(void *, int32_t, int32_t, const char *);
typedef void *(*UtilsGetter)(void *, int32_t, const char *);

enum {
    // CLIENTENGINE_INTERFACE_VERSION005 and its private interfaces, 20260709 only.
    ENGINE_USER = 8, ENGINE_FRIENDS = 13, ENGINE_APPS = 17,
    USER_LOG_ON = 1, USER_LOGGED_ON = 4,
    USER_HAS_CACHED_CREDENTIALS = 49, USER_USE_CACHED_CREDENTIALS = 50,
    USER_SET_LOGIN_INFORMATION = 54, USER_SET_LOGIN_TOKEN = 56, USER_UPDATE_TICKET = 69,
    FRIENDS_SET_PERSONA_STATE = 5, APPS_REQUEST_INFO = 7,
    // Public SDK: SteamClient017, SteamUser019, SteamUtils009 and ISteamApps008.
    CLIENT_USER = 5, CLIENT_UTILS = 9, CLIENT_APPS = 15,
    STEAM_LOGGED_ON = 1, STEAM_ID = 2, STEAM_APP_ID = 9, STEAM_SUBSCRIBED_APP = 6,
    SERVERS_CONNECTED = 101, CONNECT_FAILURE = 102, SERVERS_DISCONNECTED = 103, SHUTDOWN = 704,
};

static bool set_endpoint(const char *name, const char *address) {
    char per_process[64];
    snprintf(per_process, sizeof per_process, "%s_%d", name, getpid());
    return setenv(name, address, 1) == 0 && setenv(per_process, address, 1) == 0;
}

// Loopback ports are shared by every Android app, and GameNative uses the same
// defaults. Bind without SO_REUSEADDR, so a port that is still closing counts as busy.
static int reserve_port(uint16_t preferred, uint16_t *port) {
    for (int attempt = 0; attempt < 2; ++attempt) {
        struct sockaddr_in address = {.sin_family = AF_INET, .sin_port = htons(attempt ? 0 : preferred),
                                      .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
        socklen_t length = sizeof address;
        int fd = socket(AF_INET, SOCK_STREAM | SOCK_CLOEXEC, 0);
        if (fd < 0) return -1;
        if (bind(fd, (struct sockaddr *) &address, sizeof address) == 0 &&
            getsockname(fd, (struct sockaddr *) &address, &length) == 0) {
            *port = ntohs(address.sin_port);
            return fd;
        }
        close(fd);
    }
    return -1;
}

static bool configure_endpoints(void) {
    uint16_t master = 57343, service = 57344;
    // Hold both until both are chosen. If neither bind works, let the client try the defaults.
    int first = reserve_port(master, &master), second = reserve_port(service, &service);
    if (first >= 0) close(first);
    if (second >= 0) close(second);
    INFO("IPC ports master=%u service=%u probe=%d", master, service, first >= 0 && second >= 0);
    char address[32];
    snprintf(address, sizeof address, "127.0.0.1:%u", master);
    if (!set_endpoint("Steam3Master", address)) return false;
    snprintf(address, sizeof address, "127.0.0.1:%u", service);
    return set_endpoint("SteamClientService", address);
}

static bool configure_environment(void) {
    // Java supplies HOME, STEAM_SSL_CERT_FILE and Android's steam_appid.txt.
    char id[11];
    snprintf(id, sizeof id, "%u", app_id);
    return configure_endpoints() &&
           setenv("SteamAppId", id, 1) == 0 && setenv("SteamGameId", id, 1) == 0;
}

static void *load_library(const char *dir, const char *name) {
    // Only absolute paths in the directory whose five files Java verified by SHA-256.
    char path[PATH_MAX];
    int length = snprintf(path, sizeof path, "%s/%s", dir, name);
    if (length < 0 || (size_t) length >= sizeof path || sts2_steam_status() != STARTING) return NULL;
    return dlopen(path, RTLD_NOW | RTLD_GLOBAL);
}

static uintptr_t pinned_base(void *symbol, uintptr_t offset) {
    Dl_info image;
    if (!symbol || !dladdr(symbol, &image)) return 0;
    uintptr_t base = (uintptr_t) image.dli_fbase;
    return (uintptr_t) symbol - base == offset ? base : 0;
}

static bool init_service_ipc(void *service) {
    // steamservice.so 20260709: the first BL in SteamService_StartThread
    // (+0x22f0a4) targets InitIPC (+0x2189fc). Never start the service itself.
    void *get_server = dlsym(service, "SteamService_GetIPCServer");
    uintptr_t base = pinned_base(get_server, 0x22f070);
    if (!base) return false;
    typedef bool (*InitIPC)(void *, const char *, bool, bool, bool);
    InitIPC init = (InitIPC) (base + 0x2189fc);
    void *server = ((void *(*)(void)) get_server)();
    return server && init(server, "SteamClientService", false, false, true);
}

static int prepare_client(Host *host, const char *dir) {
    if (sts2_steam_status() != STARTING) return STOPPED;
    if (dir[0] != '/' || !configure_environment() ||
        !load_library(dir, "libtier0_s.so") || !load_library(dir, "libvstdlib_s.so") ||
        !load_library(dir, "libsteamnetworkingsockets.so")) return RUNTIME_FAILED;
    void *service = load_library(dir, "steamservice.so");
    if (!service || !init_service_ipc(service)) return RUNTIME_FAILED;
    void *client = load_library(dir, "libsteamclient.so");
    if (!client) return RUNTIME_FAILED;
    void *create = dlsym(client, "CreateInterface");
    if (!pinned_base(create, 0x1a75648)) return RUNTIME_FAILED;
    host->create_interface = create;
    int32_t (*create_global)(int32_t *) = dlsym(client, "Steam_CreateGlobalUser");
    host->create_pipe = dlsym(client, "Steam_CreateSteamPipe");
    host->connect_user = dlsym(client, "Steam_ConnectToGlobalUser");
    game.get_callback = dlsym(client, "Steam_BGetCallback");
    game.free_callback = dlsym(client, "Steam_FreeLastCallback");
    game.get_result = dlsym(client, "Steam_GetAPICallResult");
    if (!create_global || !host->create_pipe || !host->connect_user || !game.get_callback ||
        !game.free_callback || !game.get_result) return RUNTIME_FAILED;

    if (sts2_steam_status() != STARTING) return STOPPED;
    void *engine = host->create_interface("CLIENTENGINE_INTERFACE_VERSION005", NULL);
    if (!engine) return ENGINE_FAILED;
    int32_t user = create_global(&host->pipe);
    if (!user || !host->pipe) return GLOBAL_USER_FAILED;
    host->user = METHOD(engine, ENGINE_USER, EngineGetter)(engine, user, host->pipe);
    host->friends = METHOD(engine, ENGINE_FRIENDS, EngineGetter)(engine, user, host->pipe);
    host->apps = METHOD(engine, ENGINE_APPS, EngineGetter)(engine, user, host->pipe);
    return host->user && host->friends ? 0 : ENGINE_API_FAILED;
}

static int log_on(Host *host, const Launch *launch) {
    // The launcher's token is only for the first login. The client then saves a session of its own, and
    // Steam can refuse the same token on the next start (AccessDenied). GameNative and steamclient-android
    // do the same.
    if (sts2_steam_status() <= OFF) return STOPPED;
    host->cached = !host->cache_refused &&
            METHOD(host->user, USER_HAS_CACHED_CREDENTIALS, bool (*)(void *, const char *))(host->user, launch->account);
    INFO("Steam login saved_session=%d", host->cached);
    if (host->cached) {
        METHOD(host->user, USER_USE_CACHED_CREDENTIALS, bool (*)(void *, const char *, bool))(
                host->user, launch->account, true);
        if (sts2_steam_status() <= OFF) return STOPPED;
        METHOD(host->user, USER_LOG_ON, int (*)(void *, uint64_t))(host->user, launch->steam_id);
        return 0;
    }
    // The token belongs to a persistent session, so the login must also say
    // "remember": Steam treats a mismatch as a one-time login and revokes the token.
    // SteamClientFiles keeps whatever the client caches out of backups and sign-outs.
    if (sts2_steam_status() <= OFF) return STOPPED;
    METHOD(host->user, USER_SET_LOGIN_INFORMATION, void (*)(void *, const char *, const char *, bool))(
            host->user, launch->account, "", true);
    if (sts2_steam_status() <= OFF) return STOPPED;
    METHOD(host->user, USER_SET_LOGIN_TOKEN, void (*)(void *, const char *, const char *))(
            host->user, launch->token, launch->account);
    if (sts2_steam_status() <= OFF) return STOPPED;
    METHOD(host->user, USER_LOG_ON, int (*)(void *, uint64_t))(host->user, launch->steam_id);
    return 0;
}

static void pause_ms(long ms) {
    struct timespec interval = {.tv_nsec = ms * 1000000};
    nanosleep(&interval, NULL);
}

static bool logged_on(const Host *host) {
    return METHOD(host->user, USER_LOGGED_ON, bool (*)(void *))(host->user);
}

// The game's callback queue belongs exclusively to the Steamworks bridge. Bound
// each batch so a busy global queue cannot starve cancellation or deadlines.
static int poll_global(Host *host) {
    SteamCallback message;
    for (int i = 0; i < 64 && sts2_steam_status() > OFF; ++i) {
        if (!game.get_callback(host->pipe, &message)) break;
        // SteamServerConnectFailure_t is an EResult and then bool m_bStillRetrying.
        int32_t result = 0;
        bool retrying = false;
        if (message.param && message.size >= (int32_t) sizeof result) memcpy(&result, message.param, sizeof result);
        if (message.id == CONNECT_FAILURE && message.param && message.size > (int32_t) sizeof result)
            retrying = ((const unsigned char *) message.param)[sizeof result] != 0;
        game.free_callback(host->pipe);
        switch (message.id) {
            case SERVERS_CONNECTED:
                host->connected = true;
                host->login_ended = false;
                break;
            case CONNECT_FAILURE:
            case SERVERS_DISCONNECTED:
                INFO("Steam connection callback=%d result=%d retrying=%d", message.id, result, retrying);
                // LoggedInElsewhere, LogonSessionReplaced: do not fight the player's other device.
                if (host->connected && (result == 6 || result == 34)) return LOGIN_RESULT - result;
                host->login_result = result;
                // Steam reconnects by itself after losing an established connection.
                host->login_ended = !retrying && !(host->connected && message.id == SERVERS_DISCONNECTED);
                host->dropped = host->dropped || host->connected;
                host->connected = false;
                host->last_event = awake_ms();
                break;
            case SHUTDOWN:
                return STOPPED;
        }
    }
    return sts2_steam_status() > OFF ? 0 : STOPPED;
}

// Network trouble only. Never repeat a login that Steam refused: that can lock the account out.
static bool transient_login_result(int32_t result) {
    switch (result) {
        case 3:   // NoConnection
        case 10:  // Busy
        case 16:  // Timeout
        case 20:  // ServiceUnavailable
        case 35:  // ConnectFailed
        case 36:  // HandshakeFailed
        case 37:  // IOFailure
        case 38:  // RemoteDisconnect
        case 48:  // TryAnotherCM
            return true;
        default:
            return false;
    }
}

// A refused saved session, say after the player signed out of all devices, is worth one try with the token.
static bool fall_back_to_token(Host *host) {
    if (!host->cached || transient_login_result(host->login_result)) return false;
    INFO("Steam refused the saved session result=%d", host->login_result);
    host->cache_refused = true;
    host->login_ended = false;
    host->login_result = 0;
    host->last_event = awake_ms();
    return true;
}

static int wait_for_login(Host *host, const Launch *launch) {
    int64_t deadline = awake_ms() + 45000, next_login = 0;
    int retries = 0;
    while (awake_ms() < deadline) {
        int error = poll_global(host);
        if (error) return error;
        if (host->connected && logged_on(host)) return 0;
        if (host->login_ended && !host->connected) {
            if (fall_back_to_token(host)) {
                error = log_on(host, launch);
                if (error) return error;
                deadline = awake_ms() + 45000;
                continue;
            }
            if (!transient_login_result(host->login_result) || retries == 3) break;
            if (!next_login) next_login = awake_ms() + 2000;
            if (awake_ms() >= next_login) {
                ++retries;
                next_login = 0;
                host->login_ended = false;
                INFO("Steam login retry=%d", retries);
                error = log_on(host, launch);
                if (error) return error;
            }
        }
        pause_ms(25);
    }
    return LOGIN_RESULT - (host->login_result > 0 ? host->login_result : 0);
}

// A minimized app is frozen and loses its connection, as does a phone that changes networks.
// Keep the session until Steam refuses the login or the player leaves.
static int reconnect(Host *host, const Launch *launch) {
    atomic_store(&online, false);
    INFO("Steam connection lost; reconnecting");
    int64_t start = awake_ms(), delay = 2000;
    host->last_event = start;
    // Trust the login itself if the callback that announces it never comes.
    while (!logged_on(host) || (!host->connected && awake_ms() - start < 5000)) {
        pause_ms(50);
        int error = poll_global(host);
        if (error) return error;
        if (host->login_ended && fall_back_to_token(host)) {
            error = log_on(host, launch);
            if (error) return error;
            continue;
        }
        if (host->login_ended && !transient_login_result(host->login_result)) {
            return LOGIN_RESULT - (host->login_result > 0 ? host->login_result : 0);
        }
        // Step in only when Steam stopped trying, or has been silent for a while.
        if (awake_ms() - host->last_event >= (host->login_ended ? delay : 30000)) {
            INFO("Steam login again result=%d", host->login_result);
            host->login_ended = false;
            host->last_event = awake_ms();
            if (delay < 60000) delay *= 2;
            error = log_on(host, launch);
            if (error) return error;
        }
    }
    INFO("Steam reconnected ms=%d", (int) (awake_ms() - start));
    host->connected = true;
    host->dropped = false;
    atomic_store(&online, true);
    return 0;
}

static int connect_game(Host *host, const Launch *launch) {
    if (host->apps) {
        METHOD(host->apps, APPS_REQUEST_INFO, bool (*)(void *, const uint32_t *, int))(
                host->apps, &app_id, 1);
    }
    // A freshly logged-in global user is not immediately attachable to a second pipe, and the
    // first login on a device still has to fetch its licenses. Ask for the app's ownership
    // ticket here too: waiting until after the attach would leave nothing to trigger it.
    // The compatibility pack gives the whole startup 90 seconds.
    bool ticket = false;
    int attempts = 0;
    int64_t start = awake_ms(), next_ticket = start;
    while (awake_ms() - start < 30000) {
        int error = poll_global(host);
        if (error) return error;
        if (!host->connected || !logged_on(host)) {
            error = reconnect(host, launch);
            if (error) return error;
            start = next_ticket = awake_ms();
        }
        if (!ticket && awake_ms() >= next_ticket) {
            ticket = METHOD(host->user, USER_UPDATE_TICKET, bool (*)(void *, uint32_t, bool))(
                    host->user, app_id, false);
            next_ticket = awake_ms() + 2000;
        }
        if (!game.pipe) game.pipe = host->create_pipe();
        if (game.pipe == host->pipe) return GAME_PIPE_FAILED;
        ++attempts;
        if (game.pipe) game.user = host->connect_user(game.pipe);
        if (game.user) {
            game.client = host->create_interface("SteamClient017", NULL);
            INFO("Game attached attempts=%d ms=%d", attempts, (int) (awake_ms() - start));
            return game.client ? 0 : GAME_CLIENT_FAILED;
        }
        pause_ms(100);
    }
    INFO("Game attach timed out pipe=%d ticket=%d attempts=%d", game.pipe != 0, ticket, attempts);
    return game.pipe ? ATTACH_FAILED : GAME_PIPE_FAILED;
}

static int authorize_game(Host *host, const Launch *launch) {
    uint64_t expected_id = launch->steam_id;
    void *client = game.client;
    void *user = METHOD(client, CLIENT_USER, SteamGetter)(client, game.user, game.pipe, "SteamUser019");
    void *utils = METHOD(client, CLIENT_UTILS, UtilsGetter)(client, game.pipe, "SteamUtils009");
    void *apps = METHOD(client, CLIENT_APPS, SteamGetter)(
            client, game.user, game.pipe, "STEAMAPPS_INTERFACE_VERSION008");
    if (!user || !utils || !apps) return GAME_API_FAILED;

    // App data and the license list can arrive after the connection callback.
    // Requesting a ticket is NOT evidence of ownership; require the public query.
    bool requested = false, signed_on = false;
    int64_t deadline = awake_ms() + 10000;
    while (awake_ms() < deadline) {
        int error = poll_global(host);
        if (error) return error;
        if (!host->connected || !logged_on(host)) {
            error = reconnect(host, launch);
            if (error) return error;
            requested = false;
            deadline = awake_ms() + 10000;
        }
        // The game's pipe can learn of a login slightly later than the global one.
        signed_on = METHOD(user, STEAM_LOGGED_ON, bool (*)(void *))(user);
        if (!signed_on) {
            pause_ms(100);
            continue;
        }
        if (METHOD(user, STEAM_ID, uint64_t (*)(void *))(user) != expected_id ||
            METHOD(utils, STEAM_APP_ID, uint32_t (*)(void *))(utils) != app_id) return NOT_AUTHORIZED;
        if (METHOD(apps, STEAM_SUBSCRIBED_APP, bool (*)(void *, uint32_t))(apps, app_id)) return 0;
        if (!requested) {
            METHOD(host->user, USER_UPDATE_TICKET, bool (*)(void *, uint32_t, bool))(
                    host->user, app_id, false);
            requested = true;
        }
        pause_ms(100);
    }
    return signed_on ? NOT_AUTHORIZED : DISCONNECTED;
}

static void appear_online(Host *host) {
    // A headless login has no desktop friends UI to go online and receive lobby presence.
    METHOD(host->friends, FRIENDS_SET_PERSONA_STATE, void (*)(void *, int))(host->friends, 1);
}

static int serve_game(Host *host, const Launch *launch) {
    if (sts2_steam_status() != STARTING) return STOPPED;
    if (sts2_bind_steam_api(&game) != 0) return GAME_API_FAILED;
    int error = poll_global(host);
    if (error) return error;
    if (!host->connected || !logged_on(host)) error = reconnect(host, launch);
    if (error) return error;
    appear_online(host);
    if (!advance(STARTING, READY)) return STOPPED;
    (void)sts2_steam_publish_presence();

    int64_t next_check = awake_ms() + 1000;
    while (sts2_steam_status() == READY) {
        pause_ms(50);
        error = poll_global(host);
        if (error) return error;
        bool lost = host->dropped;
        if (awake_ms() >= next_check) {
            lost = lost || !logged_on(host);
            next_check = awake_ms() + 1000;
        }
        if (lost) {
            error = reconnect(host, launch);
            if (error) return error;
            appear_online(host);
            (void)sts2_steam_publish_presence();
        }
    }
    return STOPPED;
}

static void *login_worker(void *arg) {
    Launch *launch = arg;
    Host host = {0};
    int result = prepare_client(&host, launch->lib_dir);
    if (!result) INFO("Client ready; signing in");
    if (!result) result = log_on(&host, launch);
    if (!result) result = wait_for_login(&host, launch);
    if (!result) INFO("Signed in; attaching game");
    if (!result) result = connect_game(&host, launch);
    if (!result) result = authorize_game(&host, launch);
    if (!result) result = serve_game(&host, launch);
    discard_launch(launch);
    sts2_steam_clear_presence();
    INFO("Steam session ended reason=%d", result);
    finish(result);
    // Never call LogOff: Steam then revokes the refresh token that the whole launcher
    // shares, and every later login fails with AccessDenied. The connection closes with
    // the process. Nor unload the client or release pipes/interfaces underneath a game
    // thread still returning from it.
    return NULL;
}

static bool copy_string(JNIEnv *env, jstring source, char *dest, jsize bytes) {
    (*env)->GetStringUTFRegion(env, source, 0, (*env)->GetStringLength(env, source), dest);
    dest[bytes] = '\0';
    return !(*env)->ExceptionCheck(env);
}

static bool start_worker(Launch *launch) {
    pthread_t thread;
    pthread_attr_t attr;
    if (pthread_attr_init(&attr) != 0) return false;
    bool started = pthread_attr_setstacksize(&attr, 4 * 1024 * 1024) == 0 &&
                   pthread_attr_setdetachstate(&attr, PTHREAD_CREATE_DETACHED) == 0 &&
                   pthread_create(&thread, &attr, login_worker, launch) == 0;
    pthread_attr_destroy(&attr);
    return started;
}

JNIEXPORT void JNICALL Java_com_godot_game_BionicSteam_nativeStart(
        JNIEnv *env, jclass clazz, jstring lib_dir, jstring account, jstring refresh_token, jlong steam_id) {
    (void) clazz;
    if (!advance(OFF, STARTING)) return;
    jsize dir_len = lib_dir ? (*env)->GetStringUTFLength(env, lib_dir) : 0;
    if (dir_len <= 0 || dir_len >= PATH_MAX) {
        finish(RUNTIME_FAILED);
        return;
    }
    jsize name_len = account ? (*env)->GetStringUTFLength(env, account) : 0;
    jsize token_len = refresh_token ? (*env)->GetStringUTFLength(env, refresh_token) : 0;
    if (steam_id <= 0 || name_len <= 0 || token_len <= 0) {
        finish(NOT_AUTHORIZED);
        return;
    }
    size_t credentials = (size_t) name_len + (size_t) token_len + 2;
    Launch *launch = malloc(sizeof *launch + (size_t) dir_len + 1 + credentials);
    if (!launch) {
        finish(RUNTIME_FAILED);
        return;
    }
    launch->steam_id = (uint64_t) steam_id;
    launch->account = launch->lib_dir + dir_len + 1;
    launch->token = launch->account + name_len + 1;
    launch->credential_bytes = credentials;
    if (!copy_string(env, lib_dir, launch->lib_dir, dir_len) ||
        !copy_string(env, account, launch->account, name_len) ||
        !copy_string(env, refresh_token, launch->token, token_len) ||
        sts2_steam_status() != STARTING || !start_worker(launch)) {
        discard_launch(launch);
        finish(RUNTIME_FAILED);
    }
}

JNIEXPORT jint JNICALL Java_com_godot_game_BionicSteam_nativeStatus(JNIEnv *env, jclass clazz) {
    (void) env;
    (void) clazz;
    int current = sts2_steam_status();
    return current <= LOGIN_RESULT ? LOGIN_FAILED : current <= ENGINE_FAILED ? PIPE_FAILED : current;
}

void sts2_steam_stop(void) {
    finish(STOPPED);
}

JNIEXPORT void JNICALL Java_com_godot_game_BionicSteam_nativeStop(JNIEnv *env, jclass clazz) {
    (void) env;
    (void) clazz;
    sts2_steam_stop();
}
