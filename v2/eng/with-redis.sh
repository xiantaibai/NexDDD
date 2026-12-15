#!/usr/bin/env bash
# 为当前验证分配一次性的本地 Redis，密码仅在进程环境内传递。
set -euo pipefail
cd "$(dirname "$0")/.."
docker_client() {
    env -u DOCKER_HOST -u DOCKER_CONTEXT -u DOCKER_TLS -u DOCKER_TLS_VERIFY -u DOCKER_CERT_PATH docker --host=unix:///var/run/docker.sock "$@"
}
export NEXDDD_REDIS_PASSWORD=$(openssl rand -hex 24)
id=$(docker_client run --rm -d -p 127.0.0.1::6379 -e NEXDDD_REDIS_PASSWORD redis:7-alpine sh -c 'exec redis-server --save "" --appendonly no --requirepass "$NEXDDD_REDIS_PASSWORD"')
trap 'docker_client stop -t 2 "$id" >/dev/null' EXIT
mapped=$(docker_client port "$id" 6379/tcp)
export NEXDDD_REDIS_PORT=${mapped##*:}
for attempt in {1..45}; do
    if docker_client exec "$id" sh -c 'REDISCLI_AUTH="$NEXDDD_REDIS_PASSWORD" redis-cli ping' 2>/dev/null | grep -q PONG; then
        if [[ $# -eq 0 ]]; then
            bash eng/with-database.sh postgres dotnet test tests/NexDDD.Redis.Tests -m:1 -c Release --no-restore --logger "console;verbosity=detailed"
        else
            "$@"
        fi
        exit 0
    fi
    sleep 1
done
echo "Redis 启动失败。"
exit 1
