#!/usr/bin/env bash
# 使用全新本地容器和数据库，统计扩展只在试点中加载。
set -euo pipefail
cd "$(dirname "$0")/.."
export NEXDDD_PILOT=1
if [[ ${1:-} == broker ]]; then
    bash eng/with-messaging.sh --interrupt bash eng/with-redis.sh dotnet tests/NexDDD.Pilot/bin/Release/net10.0/NexDDD.Pilot.dll "$@"
    exit 0
fi
bash eng/with-messaging.sh bash eng/with-redis.sh dotnet tests/NexDDD.Pilot/bin/Release/net10.0/NexDDD.Pilot.dll "$@"
