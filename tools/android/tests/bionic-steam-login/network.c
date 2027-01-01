// Host test of the multiplayer certificate state across a lost connection. Uses a fake client and clock.
#include <time.h>
static struct timespec fake_time = {.tv_sec = 100};
static int fake_clock(clockid_t id, struct timespec *out) { (void) id; *out = fake_time; return 0; }
#define clock_gettime fake_clock
#include "bionic_steam_api.c"

#include <assert.h>

static int certificate = 100, renewals;
static bool connected = true;
int sts2_steam_status(void) { return 2; }
bool sts2_steam_online(void) { return connected; }
static int init_authentication(void *self) { (void) self; ++renewals; return certificate; }
static int authentication_status(void *self, void *out) { (void) self; (void) out; return certificate; }
static int relay_status(void *self, void *out) { (void) self; (void) out; return 100; }
static void run_frame(void *self) { (void) self; }

static int frames(int seconds) {
    while (seconds-- > 0) {
        ++fake_time.tv_sec;
        SteamAPI_ManualDispatch_RunFrame(2);
    }
    return sts2_steam_network_status();
}

int main(void) {
    static void *methods[32];
    static void **object = methods;
    methods[19] = run_frame;
    methods[22] = init_authentication;
    methods[23] = authentication_status;
    static void *utils_methods[2] = {NULL, relay_status};
    static void **utils = utils_methods;
    api.client = api.sockets = &object;
    net_utils = &utils;
    game.pipe = 2;

    assert(frames(2) == 1);
    connected = false;
    certificate = -102;
    assert(frames(600) == 2 && renewals == 0);   // Offline: busy, never failed.
    connected = true;
    assert(frames(2) == 2 && renewals >= 1);     // Back, but the certificate is not renewed yet.
    certificate = 100;
    assert(frames(1) == 1);

    // The certificate can lapse a moment before the lost connection is noticed.
    certificate = -102;
    assert(frames(3) == 2);
    certificate = 100;
    assert(frames(1) == 1);

    // Minimized during a lobby call: the frozen time does not count against it.
    begin_lobby_call(9, LOBBY_CREATED);
    fake_time.tv_sec += 3600;
    assert(frames(5) == 2);
    pending.handle = 0;
    assert(frames(1) == 1);

    // A certificate that never comes back is still reported.
    certificate = -101;
    assert(frames(50) == 2 && frames(15) == -3);
    puts("PASS: Steam network recovery");
    return 0;
}
