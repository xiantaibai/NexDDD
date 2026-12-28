#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

case "${1:-}" in
    fast)
        python3 eng/regression.py
        for project in Architecture Core Web Snowflake; do
            dotnet test "tests/NexDDD.$project.Tests" -c Release -m:1
        done
        exit 0 ;;
    integration|release)
        exec python3 eng/verify_candidate.py --tier "$1" ;;
    "") ;;
    *) echo "用法：bash v2/eng/verify.sh [fast|integration|release]" >&2; exit 2 ;;
esac

python3 eng/regression.py
python3 eng/test_candidate.py
dotnet --version
dotnet restore NexDDD.slnx -m:1 --configfile NuGet.config
dotnet build NexDDD.slnx -m:1 -c Release --no-restore
dotnet run --project samples/NexDDD.Samples.Inventory -c Release --no-build
dotnet test NexDDD.slnx -m:1 -c Release --no-build --logger trx --results-directory "${NEXDDD_TEST_RESULTS:-$PWD/artifacts/tests}"
dotnet package list --project src/NexDDD.Core --include-transitive --no-restore
python3 eng/verify_package.py
