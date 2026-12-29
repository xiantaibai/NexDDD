"""在隔离数据库中验证由本地包生成的独立项目，覆盖默认和幂等两条写入路径。"""
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from verify_examples import verify_examples
from verify_release import include_dependencies, projects, root


# <summary>使用已构建的运行库打包，仅在隔离脚本明确指定数据库后启动样例。</summary>
def main():
    engine = os.environ.get("NEXDDD_ENGINE")
    if engine not in ("postgres", "sqlserver", "mysql") or not os.environ.get("NEXDDD_TEST_PASSWORD"):
        raise SystemExit("请通过 bash eng/with-database.sh 启动模板验证。")
    with TemporaryDirectory() as directory:
        feed = Path(directory).resolve()
        for name in ("NexDDD.Core", "NexDDD.Web", "NexDDD.Provider.EntityFrameworkCore", "NexDDD.Templates"):
            subprocess.run(["dotnet", "pack", projects[name], "-c", "Release", "--no-build", "-o", feed],
                           cwd=root, check=True)
        include_dependencies(feed, database_drivers=True)
        verify_examples(feed, engine)


if __name__ == "__main__":
    main()
