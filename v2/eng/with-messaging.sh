#!/usr/bin/env bash
# 本机临时消息服务使用独立凭据，退出时关闭服务及数据库。
set -euo pipefail
cd "$(dirname "$0")/.."
source eng/local-docker.sh
export RABBITMQ_DEFAULT_USER=nex_test
export RABBITMQ_DEFAULT_PASS=$(openssl rand -hex 24)
id=$(docker_client run --rm -d -p 127.0.0.1::5672 -e RABBITMQ_DEFAULT_USER -e RABBITMQ_DEFAULT_PASS -e 'RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS=+S 2:2' rabbitmq:4-alpine)
trap 'docker_client stop -t 3 "$id" >/dev/null' EXIT
mapped=$(docker_client port "$id" 5672/tcp)
export NEXDDD_AMQP_PORT=${mapped##*:}
for attempt in {1..90}; do
    if docker_client logs "$id" 2>&1 | grep 'Server startup complete' >/dev/null; then
        docker_client exec "$id" rabbitmq-diagnostics -q server_version
        if [[ ${1:-} == --interrupt ]]; then
            shift
            # 只允许中断本脚本刚创建的容器，测试进程仅通过临时目录通知阶段变化。
            signal=$(mktemp -d)
            bash eng/with-database.sh postgres "$@" "$signal" &
            child=$!
            wait_signal() {
                for tick in {1..900}; do
                    if [[ -f "$signal/$1" ]]; then return 0; fi
                    if ! kill -0 "$child" 2>/dev/null; then return 1; fi
                    sleep 0.1
                done
                return 1
            }
            interrupt_broker() {
                wait_signal ready || return 1
                docker_client exec "$id" rabbitmqctl stop_app || return 1
                touch "$signal/offline" || return 1
                wait_signal resume || return 1
                docker_client exec "$id" rabbitmqctl start_app || return 1
                touch "$signal/online"
            }
            status=0
            interrupt_broker || status=1
            wait "$child" || status=1
            rm -f -- "$signal"/{ready,offline,resume,online}
            rmdir "$signal"
            exit "$status"
        elif [[ $# -eq 0 ]]; then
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
