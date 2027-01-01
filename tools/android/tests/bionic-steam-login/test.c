// Host test of the login worker against a fake client. No Steam code, account or network.
// Build and run with tools/android/test-bionic-steam-login.sh.
#include "bionic_steam.c"

#include <assert.h>

static int ticket_after, attach_after, pipe_after, tickets, attaches, pipes;
static bool signed_in = true, needs_ticket;

int sts2_bind_steam_api(const SteamGamePipe *source) { (void) source; return 0; }
int sts2_steam_publish_presence(void) { return 1; }
void sts2_steam_clear_presence(void) {}

static bool fake_logged_on(void *self) { (void) self; return signed_in; }
static bool fake_ticket(void *self, uint32_t app, bool b) {
    (void) self; (void) b;
    assert(app == app_id);
    return ++tickets > ticket_after;
}
static struct { int id; struct { int32_t result; bool retrying; } body; } queue[8];
static int queued, taken, logins, next_result;
static bool next_callback(int32_t pipe, SteamCallback *out) {
    (void) pipe;
    if (taken == queued) return false;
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
    assert(!strcmp(account, "fixture") && !*password && !remember);
}
static void fake_token(void *self, const char *token, const char *account) {
    (void) self;
    assert(!strcmp(token, "fixture-token") && !strcmp(account, "fixture"));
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
    return (Host) {.create_interface = fake_interface, .create_pipe = fake_pipe, .connect_user = fake_attach,
                   .pipe = 1, .user = &object};
}

static int listen_on(uint16_t port) {
    struct sockaddr_in address = {.sin_family = AF_INET, .sin_port = htons(port), .sin_addr.s_addr = htonl(INADDR_LOOPBACK)};
    int fd = socket(AF_INET, SOCK_STREAM, 0);
    assert(fd >= 0 && bind(fd, (struct sockaddr *) &address, sizeof address) == 0 && listen(fd, 1) == 0);
    return fd;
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
    assert(wait_for_login(&host, &launch) == DISCONNECTED && logins == 0);

    host = reset();
    assert(connect_game(&host) == 0 && game.user == 7 && attaches == 1 && tickets == 1);

    // The attach only works once the license arrives, and the first request comes too early.
    host = reset();
    needs_ticket = true;
    ticket_after = 1;
    assert(connect_game(&host) == 0 && tickets == 2);

    host = reset();
    pipe_after = 2;
    assert(connect_game(&host) == 0 && pipes == 3 && attaches == 1);

    host = reset();
    signed_in = false;
    assert(connect_game(&host) == DISCONNECTED && attaches == 0);

    host = reset();
    atomic_store(&status, STOPPED);
    assert(connect_game(&host) == STOPPED && attaches == 0);

    host = reset();
    host.pipe = 2;
    assert(connect_game(&host) == GAME_PIPE_FAILED && attaches == 0);

    host = reset();
    attach_after = 1 << 30;
    assert(connect_game(&host) == ATTACH_FAILED);
    finish(ATTACH_FAILED);
    assert(sts2_steam_status() == -35);
    assert(Java_com_godot_game_BionicSteam_nativeStatus(NULL, NULL) == PIPE_FAILED);
    puts("PASS: Steam login worker");
    return 0;
}
