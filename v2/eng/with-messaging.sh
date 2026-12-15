#!/usr/bin/env bash
# 本机临时消息服务使用独立凭据，退出时关闭服务及数据库。
set -euo pipefail
cd "$(dirname "$0")/.."
docker_client() {
    env -u DOCKER_HOST -u DOCKER_CONTEXT -u DOCKER_TLS -u DOCKER_TLS_VERIFY -u DOCKER_CERT_PATH docker --host=unix:///var/run/docker.sock "$@"
}
export RABBITMQ_DEFAULT_USER=nex_test
export RABBITMQ_DEFAULT_PASS=$(openssl rand -hex 24)
id=$(docker_client run --rm -d -p 127.0.0.1::5672 -e RABBITMQ_DEFAULT_USER -e RABBITMQ_DEFAULT_PASS -e 'RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS=+S 2:2' rabbitmq:4-alpine)
trap 'docker_client stop -t 3 "$id" >/dev/null' EXIT
mapped=$(docker_client port "$id" 5672/tcp)
export NEXDDD_AMQP_PORT=${mapped##*:}
for attempt in {1..90}; do
    if docker_client logs "$id" 2>&1 | grep 'Server startup complete' >/dev/null; then
        docker_client exec "$id" rabbitmq-diagnostics -q server_version
        if [[ $# -eq 0 ]]; then
            bash eng/with-redis.sh bash eng/with-database.sh postgres dotnet test tests/NexDDD.Messaging.Tests -m:1 -c Release --no-restore --logger "console;verbosity=detailed"
        else
            bash eng/with-database.sh postgres "$@"
        fi
        exit 0
    fi
    sleep 1
done
echo "RabbitMQ 启动超时。"
exit 1
