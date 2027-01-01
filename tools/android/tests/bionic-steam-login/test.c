// Host test of the login worker against a fake client. No Steam code, account or network.
// Build and run with tools/android/test-bionic-steam-login.sh.
#include "bionic_steam.c"

#include <assert.h>

static int ticket_after, attach_after, pipe_after, tickets, attaches, pipes;
static bool signed_in = true, needs_ticket;

int sts2_bind_steam_api(const SteamGamePipe *source) { (void) source; return 0; }
static int published, personas;
int sts2_steam_publish_presence(void) { ++published; return 1; }
static void fake_persona(void *self, int state) { (void) self; assert(state == 1); ++personas; }
void sts2_steam_clear_presence(void) {}

static atomic_bool held;      // The scripted events wait until the session is ready.
static int blind_checks;  // Login checks that still say no after the connection dropped.
static bool fake_logged_on(void *self) { (void) self; return blind_checks && !atomic_load(&held) ? (--blind_checks, false) : signed_in; }
static bool fake_ticket(void *self, uint32_t app, bool b) {
    (void) self; (void) b;
    assert(app == app_id);
    return ++tickets > ticket_after;
}
static struct { int id; struct { int32_t result; bool retrying; } body; } queue[16];
static int queued, taken, logins, next_result;
static bool next_callback(int32_t pipe, SteamCallback *out) {
    (void) pipe;
    if (taken == queued || atomic_load(&held)) return false;
    *out = (SteamCallback) {.id = queue[taken].id, .param = &queue[taken].body, .size = sizeof queue[taken].body};
    ++taken;
    return true;
}
static void post(int id, int result, bool retrying) {
    queue[queued].id = id;
    queue[queued].body.result = result;
    queue[queued++].body.retrying = retrying;
}
static void fake_information(void *self, const char *account, const char *password, bool remember) {
    (void) self;
    assert(!strcmp(account, "fixture") && !*password && remember);
}
static int tokens;
static void fake_token(void *self, const char *token, const char *account) {
    (void) self;
    assert(!strcmp(token, "fixture-token") && !strcmp(account, "fixture"));
    ++tokens;
}
// Each login reports next_result, then later ones connect.
static int fake_log_on(void *self, uint64_t id) {
    (void) self;
    assert(id == 42);
    ++logins;
    if (next_result) post(CONNECT_FAILURE, next_result, false);
    else post(SERVERS_CONNECTED, 0, false);
    next_result = 0;
    return 0;
}
static bool saved_session;  // The client has one, and the next login uses it.
static int saved_uses;
static bool fake_has_saved(void *self, const char *account) { (void) self; assert(!strcmp(account, "fixture")); return saved_session; }
static bool fake_use_saved(void *self, const char *account, bool remember) {
    (void) self;
    assert(saved_session && remember && !strcmp(account, "fixture"));
    ++saved_uses;
    return true;
}
static void free_nothing(int32_t pipe) { (void) pipe; }
static int32_t fake_pipe(void) { return ++pipes > pipe_after ? 2 : 0; }
static int32_t fake_attach(int32_t pipe) {
    assert(pipe == 2);
    return ++attaches > attach_after && (!needs_ticket || tickets > ticket_after) ? 7 : 0;
}
static void *fake_interface(const char *name, int *error) {
    (void) error;
    assert(!strcmp(name, "SteamClient017"));
    return &game;
}

static Host reset(void) {
    static void *methods[USER_UPDATE_TICKET + 1];
    static void **object = methods;
    methods[USER_LOG_ON] = fake_log_on;
    methods[USER_SET_LOGIN_INFORMATION] = fake_information;
    methods[USER_SET_LOGIN_TOKEN] = fake_token;
    methods[USER_LOGGED_ON] = fake_logged_on;
    methods[USER_UPDATE_TICKET] = fake_ticket;
    game = (SteamGamePipe) {.get_callback = next_callback, .free_callback = free_nothing};
    atomic_store(&status, STARTING);
    queued = taken = logins = next_result = tickets = attaches = pipes = ticket_after = attach_after = pipe_after = 0;
    signed_in = true;
    needs_ticket = false;
    saved_session = false;
    saved_uses = tokens = 0;
    methods[USER_HAS_CACHED_CREDENTIALS] = fake_has_saved;
    methods[USER_USE_CACHED_CREDENTIALS] = fake_use_saved;
    blind_checks = published = personas = 0;
    atomic_store(&online, true);
    methods[FRIENDS_SET_PERSONA_STATE] = fake_persona;
    return (Host) {.create_interface = fake_interface, .create_pipe = fake_pipe, .connect_user = fake_attach,
                   .pipe = 1, .user = &object, .friends = &object};
}

static Host connected_host(void) {
    Host host = reset();
    host.connected = true;
    return host;
}

static int listen_on(uint16_t port) {
    struct sockaddr_in address = {.sin_family = AF_INET, .sin_port = htons(port), .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    assert(fd >= 0 && bind(fd, (struct sockaddr *) &address, sizeof address) == 0 && listen(fd, 1) == 0);
    return fd;
}

// Runs a ready session in the background until the scripted events have played out.
typedef struct { Host host; const Launch *launch; int result; } Session;
static void *serve(void *arg) {
    Session *session = arg;
    session->result = serve_game(&session->host, session->launch);
    finish(session->result);
    return NULL;
}
static int play_session(Host host, const Launch *launch, int ms) {
    Session session = {.host = host, .launch = launch};
    pthread_t thread;
    session.host.connected = true;
    atomic_store(&held, true);
    assert(pthread_create(&thread, NULL, serve, &session) == 0);
    while (sts2_steam_status() == STARTING) pause_ms(5);
    atomic_store(&held, false);
    for (int i = 0; i < ms / 50 && sts2_steam_status() > OFF; ++i) pause_ms(50);
    int seen = sts2_steam_status();
    sts2_steam_stop();
    pthread_join(thread, NULL);
    return seen == READY ? READY : session.result;
}

static void test_reconnect(const Launch *launch) {
    // Steam comes back by itself: no second login, and the player is shown online again.
    Host host = reset();
    post(SERVERS_DISCONNECTED, 3, false);
    post(CONNECT_FAILURE, 3, true);
    post(SERVERS_CONNECTED, 0, false);
    assert(play_session(host, launch, 1000) == READY);
    assert(logins == 0 && personas == 2 && published == 2 && sts2_steam_online());

    // Steam gives up for a network reason: sign in again.
    host = reset();
    post(SERVERS_DISCONNECTED, 3, false);
    post(CONNECT_FAILURE, 3, false);
    blind_checks = 20;
    assert(play_session(host, launch, 4000) == READY);
    assert(logins == 1 && personas == 2 && sts2_steam_online());

    // By then the client has a saved session: reconnect with it.
    host = reset();
    saved_session = true;
    post(SERVERS_DISCONNECTED, 3, false);
    post(CONNECT_FAILURE, 3, false);
    blind_checks = 20;
    assert(play_session(host, launch, 4000) == READY && saved_uses == 1 && tokens == 0);

    // Steam refuses the login, or another device took over the session: stop and say why.
    host = reset();
    post(SERVERS_DISCONNECTED, 3, false);
    post(CONNECT_FAILURE, 15, false);
    blind_checks = 1000;
    assert(play_session(host, launch, 1000) == -215 && logins == 0);
    host = reset();
    post(SERVERS_DISCONNECTED, 34, false);
    assert(play_session(host, launch, 1000) == -234 && logins == 0);

    // Still offline: the game keeps its session, and leaving the game ends it at once.
    host = reset();
    post(SERVERS_DISCONNECTED, 3, false);
    blind_checks = 1000;
    assert(play_session(host, launch, 1000) == READY && !sts2_steam_online());
    assert(sts2_steam_status() == STOPPED);
}

int main(void) {
    char name[64];
    assert(configure_environment());
    assert(!strcmp(getenv("Steam3Master"), "127.0.0.1:57343"));
    assert(!strcmp(getenv("SteamClientService"), "127.0.0.1:57344"));
    int busy = listen_on(57343);
    assert(configure_environment());
    assert(strcmp(getenv("Steam3Master"), "127.0.0.1:57343") && strcmp(getenv("Steam3Master"), "127.0.0.1:0"));
    assert(strcmp(getenv("Steam3Master"), getenv("SteamClientService")));
    snprintf(name, sizeof name, "Steam3Master_%d", getpid());
    assert(!strcmp(getenv("Steam3Master"), getenv(name)));
    close(busy);

    Launch launch = {.steam_id = 42, .account = "fixture", .token = "fixture-token"};
    Host host = reset();
    post(CONNECT_FAILURE, 3, true);  // Interim: Steam is still trying by itself.
    post(SERVERS_CONNECTED, 0, false);
    assert(wait_for_login(&host, &launch) == 0 && logins == 0);

    host = reset();
    next_result = 48;
    assert(log_on(&host, &launch) == 0 && wait_for_login(&host, &launch) == 0 && logins == 2);

    // From the second start on, the client's own session is used and the token stays untouched.
    host = reset();
    saved_session = true;
    assert(log_on(&host, &launch) == 0 && wait_for_login(&host, &launch) == 0);
    assert(logins == 1 && saved_uses == 1 && tokens == 0);

    // Steam refuses the saved session: one try with the token.
    host = reset();
    saved_session = true;
    next_result = 15;
    assert(log_on(&host, &launch) == 0 && wait_for_login(&host, &launch) == 0);
    assert(logins == 2 && saved_uses == 1 && tokens == 1);

    // It refuses both: stop.
    host = reset();
    saved_session = true;
    next_result = 15;
    assert(log_on(&host, &launch) == 0);
    next_result = 15;
    assert(wait_for_login(&host, &launch) == -215 && logins == 2 && tokens == 1);

    // A network failure says nothing about the saved session.
    host = reset();
    saved_session = true;
    next_result = 3;
    assert(log_on(&host, &launch) == 0 && wait_for_login(&host, &launch) == 0);
    assert(logins == 2 && saved_uses == 2 && tokens == 0);

    // A refused login is never repeated, and its reason reaches the player.
    host = reset();
    next_result = 5;
    assert(log_on(&host, &launch) == 0 && wait_for_login(&host, &launch) == -205 && logins == 1);
    finish(-205);
    assert(sts2_steam_status() == -205);
    assert(Java_com_godot_game_BionicSteam_nativeStatus(NULL, NULL) == LOGIN_FAILED);

    host = reset();
    host.connected = true;
    post(SERVERS_DISCONNECTED, 3, false);
    post(SERVERS_CONNECTED, 0, false);  // Dropped right after the login, and back again.
    assert(wait_for_login(&host, &launch) == 0 && logins == 0);

    test_reconnect(&launch);

    host = connected_host();
    assert(connect_game(&host, &launch) == 0 && game.user == 7 && attaches == 1 && tickets == 1);

    // The attach only works once the license arrives, and the first request comes too early.
    host = connected_host();
    needs_ticket = true;
    ticket_after = 1;
    assert(connect_game(&host, &launch) == 0 && tickets == 2);

    host = connected_host();
    pipe_after = 2;
    assert(connect_game(&host, &launch) == 0 && pipes == 3 && attaches == 1);

    host = connected_host();
    blind_checks = 3;  // Dropped before the game attached.
    assert(connect_game(&host, &launch) == 0 && attaches == 1);

    host = connected_host();
    atomic_store(&status, STOPPED);
    assert(connect_game(&host, &launch) == STOPPED && attaches == 0);

    host = connected_host();
    host.pipe = 2;
    assert(connect_game(&host, &launch) == GAME_PIPE_FAILED && attaches == 0);

    host = connected_host();
    attach_after = 1 << 30;
    assert(connect_game(&host, &launch) == ATTACH_FAILED);
    finish(ATTACH_FAILED);
    assert(sts2_steam_status() == -35);
    assert(Java_com_godot_game_BionicSteam_nativeStatus(NULL, NULL) == PIPE_FAILED);
    puts("PASS: Steam login worker");
    return 0;
}
