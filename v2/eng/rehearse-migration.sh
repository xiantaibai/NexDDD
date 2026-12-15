#!/usr/bin/env bash
# 旧入口和新宿主在不同进程运行，避免同时加载两个版本的 Core。
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build tests/Fixtures/LegacyCallback -m:1 -c Release --configfile NuGet.config
dotnet build tests/NexDDD.Migration -m:1 -c Release --configfile NuGet.config
bash eng/with-messaging.sh bash eng/with-redis.sh dotnet run -c Release --no-build --project tests/NexDDD.Migration -- \
    "$PWD/tests/Fixtures/LegacyCallback/bin/Release/net8.0/LegacyCallback.dll"
