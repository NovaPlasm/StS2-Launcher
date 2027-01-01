#!/usr/bin/env bash
# Builds GameNetworkingSockets for this (Linux) machine into native/.
# Needs: git cmake ninja-build g++ libssl-dev libprotobuf-dev protobuf-compiler
set -euo pipefail

COMMIT=27706bd740db333167f4c6b7f7bf7723479f8aaa
HERE="$(cd "$(dirname "$0")" && pwd)"
WORK="$HERE/obj/gns"

if [ ! -d "$WORK/.git" ]; then
    mkdir -p "$WORK"
    git -C "$WORK" init -q
    git -C "$WORK" fetch -q --depth 1 https://github.com/ValveSoftware/GameNetworkingSockets "$COMMIT"
    git -C "$WORK" checkout -q FETCH_HEAD
    git -C "$WORK" apply "$HERE/gns-steam.patch"
fi

cmake -S "$WORK" -B "$WORK/build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_STATIC_LIB=OFF -DCMAKE_BUILD_RPATH='$ORIGIN' >/dev/null
ninja -C "$WORK/build"

mkdir -p "$HERE/native"
LIB="$WORK/build/bin/libGameNetworkingSockets.so"
cp "$LIB" "$HERE/native/"
# Distros ship different versions of these two, so keep them next to the library.
ldd "$LIB" | awk '/libprotobuf|libcrypto/ { print $3 }' | xargs -I{} cp -L {} "$HERE/native/"
