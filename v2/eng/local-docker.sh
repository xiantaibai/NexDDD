#!/usr/bin/env bash
# 只连接本机 Docker，忽略宿主的远程上下文。Git Bash 不能把容器内的路径转换成 Windows 路径。
docker_client() {
    local endpoint=unix:///var/run/docker.sock
    case "$(uname -s)" in
        MINGW*|MSYS*|CYGWIN*) endpoint=npipe:////./pipe/docker_engine ;;
    esac
    env -u DOCKER_HOST -u DOCKER_CONTEXT -u DOCKER_TLS -u DOCKER_TLS_VERIFY -u DOCKER_CERT_PATH \
        MSYS_NO_PATHCONV=1 docker --host="$endpoint" "$@"
}
