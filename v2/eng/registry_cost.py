"""在仓库外分别还原原生 EF 与 NexDDD 项目，使用同一套输入、断言和计量方法。"""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from time import perf_counter
import xml.etree.ElementTree as ET

from candidate_evidence import archived, digest
from verify_release import include_dependencies, require, root

source = root / "tests/MeterRegistry"
modules = {"NexDDD.Core", "NexDDD.Provider.EntityFrameworkCore"}


def count(path):
    # 试验源码使用单行或 XML 注释，按物理行计，括号独占一行也计入。
    rows = [x.strip() for x in path.read_text().splitlines() if x.strip() and not x.lstrip().startswith("//")]
    require(not any("/*" in x for x in rows), "计数器不支持块注释")
    return dict(lines=len(rows), types=sum(bool(re.match(
        r"(?:(?:public|private|internal|abstract|static|sealed|partial|readonly) )*(?:class|record|struct|interface|enum) ", x))
        for x in rows))


def prepare(app, arm):
    app.mkdir()
    for folder in ("Common", arm, "Tests"):
        for path in (source/folder).glob("*.cs*"):
            require(path.suffix in {".cs", ".csproj"} and not (app/path.name).exists(), "文件冲突")
            shutil.copyfile(path, app/path.name)


def diagnostic(output):
    # 仅匹配已知能力，不向调用方回显原始异常、连接属性或业务入参。
    if "NU1603" in output:
        return "NU1603 离线包版本不足。检查 Meters.csproj 的 EF Core 与 Relational 引用并固定到本地源的 10.0.16。"
    if "No service for type 'NexDDD.Context.ITenantAccess'" in output:
        return "缺少租户授权 ITenantAccess。在 AddNexDDD 后调用 AddMultiTenancy<Session>，先建立主体再进入租户。"
    if "写入权限依赖的字段须配置为并发令牌" in output:
        return "商户写入条件缺少并发令牌。在 OnModelCreating 调用 Property(x => x.Merchant).IsConcurrencyToken()。"
    code = re.search(r"\b(?:CS|NU)[0-9]{4}\b", output)
    return "档案验证失败，检查 SDK、离线源及隔离库配置。" + (code[0] if code else "")


def diagnose(packages):
    probes = [
        ("Native", "Meters.csproj", r'^ *<PackageReference Include="Microsoft.EntityFrameworkCore.*$', "NU1603"),
        ("Nex", "Setup.cs", r'\.AddMultiTenancy<Session>\(.*connection\)', "ITenantAccess"),
        ("Nex", "Setup.cs", r'^ *meter\.Property.*IsConcurrencyToken\(\);$', "IsConcurrencyToken")
    ]
    errors = []
    for arm, file, pattern, capability in probes:
        def omit(app):
            target = app/file
            text, n = re.subn(pattern, "", target.read_text(), flags=re.M)
            require(n > 0, "未复现指定配置遗漏")
            target.write_text(text)
        with TemporaryDirectory() as tmp:
            before = perf_counter()
            try:
                exercise(Path(tmp).resolve(), arm, packages, omit)
            except SystemExit as exc:
                require(capability in str(exc), f"{capability} 未得到对应诊断，{exc}")
                errors.append(dict(arm=arm, diagnostic=str(exc), elapsedMs=round((perf_counter()-before)*1000, 2)))
                print(exc)
            else:
                raise SystemExit("错误配置意外通过 " + capability)
    return errors


def exercise(work, arm, packages, omit=None):
    version, origin, hashes = packages
    app, feed, cache = work/"app", work/"feed", work/"cache"
    require(not work.is_relative_to(root.parent), "必须在仓库外执行")
    prepare(app, arm)
    feed.mkdir()
    include_dependencies(feed)
    if arm == "Nex":
        # 试点项目的默认版本随原包归档。新候选只能在临时副本中替换版本并逐包复核。
        project = app/"Meters.csproj"
        project.write_text(project.read_text().replace("[2.0.0-alpha.2]", f"[{version}]"))
        for module in modules:
            shutil.copy(origin/f"{module}.{version}.nupkg", feed)
    project = app/"Meters.csproj"
    if omit:
        omit(app)
    spec = ET.parse(project)
    direct = {n.get("Include"): n.get("Version") for n in spec.iter("PackageReference")}
    require(not any(n.tag in ("ProjectReference", "Import", "Compile") for n in spec.iter()), "禁止源码引用")
    env = dict(os.environ, DOTNET_CLI_HOME=str(work/"home"), NUGET_PACKAGES=str(cache), DOTNET_NOLOGO="1",
               ImportDirectoryBuildProps="false", ImportDirectoryBuildTargets="false")
    timings = {}

    def execute(key, *args):
        start = perf_counter()
        result = subprocess.run(args, cwd=app, env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        if result.returncode:
            raise SystemExit(diagnostic(result.stdout))
        for line in result.stdout.splitlines():
            if line.startswith(("首笔建档", "同版本双写", "档案黑盒")):
                print(line)
        timings[key] = round((perf_counter()-start)*1000, 2)

    execute("restore", "dotnet", "restore", "--source", feed)
    assets = json.loads((app/"obj/project.assets.json").read_text())
    require(list(map(Path, assets["packageFolders"])) == [cache], "非隔离包缓存")
    selected = {}
    for identity, item in assets["libraries"].items():
        name, actual = identity.split("/")
        require(item["type"] == "package" and not name.startswith(("DotNetCore.CAP", "StackExchange.Redis",
                "RabbitMQ", "NexDDD.Provider.Snowflake")), "发现多余组件")
        path = cache/item["path"]
        require(Path(json.loads((path/".nupkg.metadata").read_text())["source"]) == feed, "还原来源错误")
        if name.startswith("NexDDD."):
            package, = path.glob("*.nupkg")
            selected[name] = digest(package)
            require(actual == version and selected[name] == hashes[f"{name}.{version}.nupkg"], "包摘要错误")
    require(set(selected) == (modules if arm == "Nex" else set()), "框架依赖不符")
    execute("build", "dotnet", "build", "-c", "Release", "--no-restore")
    result = work/"checks.json"
    execute("isolatedRun", "bash", root/"eng/with-database.sh", "postgres",
            "dotnet", app/"bin/Release/net10.0/Meters.dll", result)
    checks = json.loads(result.read_text())
    timings["environmentAndLaunch"] = round(timings["isolatedRun"]-checks["elapsedMs"], 2)
    files = {p.name: count(p) for p in sorted(app.glob("*.cs"))}
    components = {
        "domain": ["Domain.cs"], "contracts": ["Contracts.cs"], "storage": ["Setup.cs"],
        "write": ["Registry.cs"], "query": ["Lookup.cs"], "tests": ["Program.cs", "TraceSql.cs"]
    }
    require(set(files) == {name for names in components.values() for name in names}, "有未计入的手写文件")
    components["application"] = [f for f in files if f not in components["tests"]]
    costs = {section: {key: sum(files[f][key] for f in names) for key in ("lines", "types")}
             for section, names in components.items()}
    costs["project"] = count(project)
    print(arm, "代码成本", costs)
    return dict(direct=direct, libraries=sorted(assets["libraries"]), sha256=selected, files=files, costs=costs,
                milliseconds=timings, **checks)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    parser.add_argument("--arm", choices=("Native", "Nex"))
    parser.add_argument("--diagnose", action="store_true")
    parser.add_argument("--packages", type=Path)
    args = parser.parse_args()
    if args.packages:
        from verify_onboarding import target_packages
        packages = target_packages(args.packages.resolve())
    else:
        packages = archived(root)
    if args.diagnose:
        args.output.write_text(json.dumps(diagnose(packages), ensure_ascii=False, indent=2) + "\n")
        raise SystemExit(0)
    results = {}
    for arm in ([args.arm] if args.arm else ["Native", "Nex"]):
        with TemporaryDirectory() as tmp:
            results[arm] = exercise(Path(tmp).resolve(), arm, packages)
    if len(results) == 2:
        require(results["Native"]["cases"] == results["Nex"]["cases"], "黑盒用例不同")
        for name in ("Microsoft.EntityFrameworkCore/", "Npgsql.EntityFrameworkCore.PostgreSQL/"):
            left, right = [[p for p in result["libraries"] if p.startswith(name)] for result in results.values()]
            require(left == right and len(left) == 1, "两端版本不一致")
    args.output.write_text(json.dumps(results, ensure_ascii=False, indent=2) + "\n")
