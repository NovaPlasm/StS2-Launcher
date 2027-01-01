#pragma once

#include <stdbool.h>
#include <stdint.h>
#include <time.h>

// Never log account names, SteamIDs or tokens.
#ifdef __ANDROID__
#include <android/log.h>
#define INFO(...) __android_log_print(ANDROID_LOG_INFO, "Sts2Steam", __VA_ARGS__)
#else
#include <stdio.h>
#define INFO(...) fprintf(stderr, __VA_ARGS__)
#endif

// Process-wide, published only after the game pipe is bound to the authorized user/app.
typedef struct {
    int32_t user;
    int32_t id;
    void *param;
    int32_t size;
} SteamCallback;

typedef struct {
    int32_t pipe;
    int32_t user;
    void *client;  // SteamClient017
    bool (*get_callback)(int32_t, SteamCallback *);
    void (*free_callback)(int32_t);
    bool (*get_result)(int32_t, uint64_t, void *, int, int, bool *);
} SteamGamePipe;

// Implemented by the game API bridge. Nonzero rejects missing interfaces.
int sts2_bind_steam_api(const SteamGamePipe *game);
// 0 off, 1 pending, 2 ready, negative terminal error (-31..-37: which pipe step
// failed; -200 and below: login failed, minus Steam's EResult). Nonblocking.
int sts2_steam_status(void);

// False while a signed-in session is reconnecting. The status stays READY meanwhile, because the
// compatibility pack ends the Steam session for good on any other value.
bool sts2_steam_online(void);

// Android freezes a minimized app, and the engine stops its frames. Milliseconds that leave such
// gaps out, so they cannot use up a deadline. Each source file keeps its own clock, for one thread.
static inline int64_t awake_ms(void) {
    static int64_t last, awake;
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    int64_t now = (int64_t) t.tv_sec * 1000 + t.tv_nsec / 1000000;
    if (last && now - last < 5000) awake += now - last;
    last = now;
    return awake;
}

// Publish/clear the app-level rich-presence status after the authorized game pipe is ready.
// These functions operate only on the verified SteamFriends interface.
int sts2_steam_publish_presence(void);
void sts2_steam_clear_presence(void);

// Steamworks.NET manual-dispatch entrypoints used by the managed callback dispatcher.
bool SteamAPI_ManualDispatch_GetNextCallback(int pipe, SteamCallback *msg);
void SteamAPI_ManualDispatch_FreeLastCallback(int pipe);
