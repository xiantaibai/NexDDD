#!/usr/bin/env bash
# 每次只创建一个临时测试库，随机凭据与端口不写入仓库。
set -euo pipefail
cd "$(dirname "$0")/.."
kind=${1:?请指定 postgres、mysql 或 sqlserver}
shift
secret=$(openssl rand -hex 22)Z9z!
export NEXDDD_ENGINE="$kind"
docker_client() {
    env -u DOCKER_HOST -u DOCKER_CONTEXT -u DOCKER_TLS -u DOCKER_TLS_VERIFY -u DOCKER_CERT_PATH docker --host=unix:///var/run/docker.sock "$@"
}
case "$kind" in
    postgres)
        export POSTGRES_PASSWORD="$secret"
        port=5432
        args=(-e POSTGRES_PASSWORD -e POSTGRES_DB=nexddd_test postgres:17-alpine)
        if [[ "${NEXDDD_PILOT:-}" == 1 ]]; then args+=(-c shared_preload_libraries=pg_stat_statements); fi
        readiness=(pg_isready -U postgres -h 127.0.0.1)
        ;;
    mysql)
        export MYSQL_ROOT_PASSWORD="$secret"
        port=3306
        args=(-e MYSQL_ROOT_PASSWORD -e MYSQL_DATABASE=nexddd_test mysql:8.4)
        readiness=(mysqladmin ping -h 127.0.0.1)
        ;;
    sqlserver)
        [[ "${ACCEPT_EULA:-}" = Y ]] || { echo "须由使用者确认 SQL Server 许可。"; exit 2; }
        export MSSQL_SA_PASSWORD="$secret"
        port=1433
        args=(-e MSSQL_SA_PASSWORD -e ACCEPT_EULA -e MSSQL_PID=Developer mcr.microsoft.com/mssql/server:2022-latest)
        # 在并发启动多个测试类之前先准备共用数据库，避免并发建库。
        readiness=(sh -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost -U sa -Q "$1"'
            sql-ready "IF DB_ID(N'nexddd_test') IS NULL CREATE DATABASE [nexddd_test]")
        ;;
    *) echo "未知数据库类型"; exit 2 ;;
esac
id=$(docker_client run --rm -d -p "127.0.0.1::$port" "${args[@]}")
trap 'docker_client stop -t 2 "$id" >/dev/null' EXIT
mapped=$(docker_client port "$id" "$port/tcp")
export NEXDDD_TEST_PORT=${mapped##*:}
export NEXDDD_TEST_PASSWORD="$secret"
for attempt in {1..90}; do
    if docker_client exec "$id" "${readiness[@]}" >/dev/null 2>&1; then
        if [[ $# -eq 0 ]]; then
            dotnet test tests/NexDDD.Database.Tests -m:1 -c Release --no-restore --logger "console;verbosity=detailed"
        else
            "$@"
        fi
        exit 0
    fi
    sleep 1
done
echo "隔离数据库启动超时。"
exit 1
