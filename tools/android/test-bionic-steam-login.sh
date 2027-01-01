#!/usr/bin/env bash
# Offline host test of android/src/main/cpp/bionic_steam*.c. Needs a C compiler and a JDK. Takes about 45 seconds.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -P)"
JDK="${JAVA_HOME:-$(dirname "$(dirname "$(readlink -f "$(command -v javac)")")")}"
temp=$(mktemp -d)
trap 'rm -rf "$temp"' EXIT
for name in network test; do
  cc -std=gnu17 -g -Wall -Wextra -fsanitize=address,undefined -I"$ROOT/android/src/main/cpp" \
    -I"$JDK/include" -I"$JDK/include/linux" "$ROOT/tools/android/tests/bionic-steam-login/$name.c" \
    -o "$temp/$name" -ldl -lpthread
  "$temp/$name"
done
