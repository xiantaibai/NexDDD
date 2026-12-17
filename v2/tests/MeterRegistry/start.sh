#!/usr/bin/env bash
# 只读取显式离线源和试点样例，每次创建全新的应用目录与缓存。
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
mode=${1:?请选择 memory 或 database}
case "$mode" in
    memory|database) ;;
    *) echo '请选择 memory 或 database'; exit 2 ;;
esac
feed=$(realpath "${FEED:?请设置 FEED 为已核验的离线包目录}")
(cd "$feed" && sha256sum --quiet -c "$here/$mode.sha256")
work=$(mktemp -d)
echo "独立工作目录 $work"
cd "$work"
export NUGET_PACKAGES="$work/cache" DOTNET_CLI_HOME="$work/home" DOTNET_NOLOGO=1
export ImportDirectoryBuildProps=false ImportDirectoryBuildTargets=false
if [[ "$mode" == memory ]]; then
    dotnet new install "$feed/NexDDD.Templates.2.0.0-alpha.2.nupkg"
    dotnet new nexddd -n Starter -o app
    dotnet restore app --source "$feed"
    dotnet run --project app -c Release --no-restore
else
    mkdir app
    cp "$here"/{Common,Nex,Tests}/*.cs "$here/Nex/Meters.csproj" app/
    dotnet restore app --source "$feed"
    dotnet build app -c Release --no-restore
    bash "$here/../../eng/with-database.sh" postgres dotnet "$work/app/bin/Release/net10.0/Meters.dll" "$work/checks.json"
fi
