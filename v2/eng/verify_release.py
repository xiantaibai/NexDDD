"""在仓库外生成本地候选、隔离缓存和消费项目，全程不访问发布服务。"""
import argparse
from candidate_evidence import archived, history, describe, resolved, seed, stage, local_preview
from candidate_version import version
import json
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import ZipFile

root = Path(__file__).resolve().parents[1]
manifest = (root / "eng/candidate-packages.txt").read_text().splitlines()
projects = {p.stem: p for folder in ("src", "templates") for p in (root / folder).rglob("*.csproj")
            if ET.parse(p).findtext(".//IsPackable") == "true"}


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def run(*args, cwd=root, env=None):
    subprocess.run(args, cwd=cwd, env=env, check=True)


def pack(target):
    require(set(manifest) == set(projects) and len(manifest) == len(projects), "候选清单不匹配")
    for name in manifest:
        run("dotnet", "pack", projects[name], "--no-build", "-c", "Release", "-o", target)
        with ZipFile(target / f"{name}.{version}.nupkg") as archive:
            spec = ET.fromstring(archive.read(f"{name}.nuspec"))
            require(spec.findtext(".//{*}id") == name and spec.findtext(".//{*}version") == version, name)
            files = archive.namelist()
            require(not any("/obj/" in p or "/bin/" in p or "appsettings" in p for p in files), name)
            if name == "NexDDD.Templates":
                require(any(p.endswith("/.template.config/template.json") for p in files), "模板元数据缺失")
                names = {json.loads(archive.read(p))["shortName"] for p in files if p.endswith("/.template.config/template.json")}
                require({"nexddd", "nexddd-api"} <= names, "模板包应同时提供控制台与博客接口")
            else:
                require([p for p in files if p.endswith(".dll")] == [f"lib/net10.0/{name}.dll"], name)
            for item in spec.findall(".//{*}dependency"):
                if item.get("id").startswith("NexDDD."):
                    require(item.get("id") in manifest and item.get("version") == version, "跨包依赖版本不一致")
    require(len(list(target.glob("*.nupkg"))) == len(manifest), "候选包数不一致")


def include_dependencies(feed, *, database_drivers=False):
    # 复制已经通过还原的外部依赖，消费过程只从全新的本地源读取。
    sources = [*projects.values(), *(root / "samples").glob("*/*.csproj")]
    if database_drivers:
        sources.append(root / "tests/NexDDD.Database.Tests/NexDDD.Database.Tests.csproj")
    for project in sources:
        assets = json.loads((project.parent / "obj/project.assets.json").read_text())
        for entry in assets["libraries"].values():
            if entry["type"] != "package":
                continue
            folder = next(Path(p) / entry["path"] for p in assets["packageFolders"]
                          if (Path(p) / entry["path"]).exists())
            package, = folder.glob("*.nupkg")
            require(not package.name.lower().startswith("nexddd."), "禁止从旧缓存复制框架包")
            if not (feed / package.name).exists():
                shutil.copy(package, feed)


def sample(work, name, publisher=False):
    app = work / (name + ".Publisher" if publisher else name)
    shutil.copytree(root / "samples" / name, app, ignore=shutil.ignore_patterns("obj", "bin"))
    project, = app.glob("*.csproj")
    tree = ET.parse(project)
    versions = {p.get("Include"): p.get("Version") for p in
                ET.parse(root / "Directory.Packages.props").iter("PackageVersion")}
    for dependency in tree.iter("ProjectReference"):
        identity = Path(dependency.get("Include")).stem
        require(identity in manifest or identity in {"Company.NexDDD.Ids", "NexDDD.Samples.Trading"}, f"未知示例引用 {identity}")
        dependency.tag = "PackageReference"
        dependency.set("Include", identity)
        dependency.set("Version", f"[{version}]")
    for item in tree.iter("PackageReference"):
        if "Version" not in item.attrib:
            item.set("Version", versions[item.get("Include")])
    properties = ET.SubElement(tree.getroot(), "PropertyGroup")
    for key, value in {"TargetFramework": "net10.0", "ImplicitUsings": "enable", "Nullable": "enable",
                       "Version": version}.items():
        ET.SubElement(properties, key).text = value
    if publisher:
        flags = ET.Element("PropertyGroup")
        ET.SubElement(flags, "PublisherOnly").text = "true"
        tree.getroot().insert(0, flags)
    tree.write(project, encoding="utf-8")
    return project


def verify(work, output, clean_only=False, previous=None):
    target = work / "packages"
    target.mkdir()
    reuse = False
    preview = local_preview(previous, manifest) if previous is not None else None
    if not clean_only and preview is None:
        old, origin, hashes = archived(root)
        reuse = old == version
    if reuse:
        for file in hashes:
            shutil.copy(origin / file, target)
    else:
        pack(target)
    evidence = describe(target, root)
    evidence["mode"] = "temporary" if clean_only else "original" if reuse else "upgrade"
    if preview is not None:
        evidence["mode"] = "local-preview"
        evidence["previousSha256"] = preview[2]
    if reuse:
        previous = json.loads(history.read_text())
        require(evidence["sha256"] == hashes, "原包复制后摘要不一致")
        require(set(manifest) == set(evidence["dependencies"]), "原包清单不一致")
        evidence["validationHead"] = evidence["head"]
        evidence["head"] = previous["head"]
    evidence["source"] = "本轮隔离文件源 feed，缓存内的框架包均已核对 SHA-256"
    consumers = []
    feed = work / "feed"
    shutil.copytree(target, feed)
    include_dependencies(feed)
    (work / "NuGet.config").write_text('<configuration><packageSources><clear/>'
                                      '<add key="local" value="feed"/></packageSources></configuration>')
    env = dict(os.environ, DOTNET_CLI_HOME=str(work / "home"), NUGET_PACKAGES=str(work / "cache"),
               DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="1")
    def invoke(*args):
        run("dotnet", *args, cwd=work, env=env)

    def check(project, database=False, company=False, messaging=None):
        require("ProjectReference" not in project.read_text(), "消费端存在项目引用")
        invoke("restore", project, "--configfile", work / "NuGet.config", "-m:1")
        evidence["clean"][project.parent.name] = resolved(project, work / "cache", feed, evidence)
        consumers.append(project)
        assets = json.loads((project.parent / "obj/project.assets.json").read_text())
        if company:
            invoke("pack", project, "--no-restore", "-c", "Release", "-o", feed)
            return
        invoke("build", project, "--no-restore", "-c", "Release", "-m:1")
        command = ["dotnet", "run", "--project", project, "--no-build", "-c", "Release"]
        if messaging:
            libs = {item.split("/")[0] for item in assets["libraries"]}
            require({"NexDDD.Provider.Cap", "NexDDD.Provider.Cap.PostgreSql",
                     "NexDDD.Provider.EntityFrameworkCore"} <= libs, "缺少消息组合依赖")
            require(("NexDDD.Provider.Redis" in libs) == (messaging == "groups"), "Redis 依赖边界错误")
            if messaging == "groups":
                command = ["bash", root / "eng/with-redis.sh", *command, "--", "--groups"]
            command = ["bash", root / "eng/with-messaging.sh", *command]
        if database:
            command = ["bash", root / "eng/with-database.sh", "postgres", *command]
        run(*command, cwd=work, env=env)
        print("隔离消费通过", project.stem, messaging or "", flush=True)

    check(sample(work, "Company.NexDDD.Ids"), company=True)
    check(sample(work, "NexDDD.Samples.MeterIds"))
    for name in ["NexDDD.Samples.Basic", "NexDDD.Samples.Basic.Database", "NexDDD.Samples.Trading"]:
        check(sample(work, name), database=name != "NexDDD.Samples.Basic")
    # 仅在临时源打包示例的业务程序集，两个消息进程都通过包引用该程序集。
    trading = work / "NexDDD.Samples.Trading/NexDDD.Samples.Trading.csproj"
    invoke("pack", trading, "--no-build", "-c", "Release", "-o", feed)
    check(sample(work, "NexDDD.Samples.Trading.Messaging", publisher=True), messaging="publisher")
    check(sample(work, "NexDDD.Samples.Trading.Messaging"), messaging="groups")
    invoke("new", "install", target / f"NexDDD.Templates.{version}.nupkg")
    invoke("new", "nexddd", "-n", "WaterWorks", "-o", "WaterWorks")
    check(work / "WaterWorks/WaterWorks.csproj")
    # 编译装有全部组件的消费端，核对可选包的还原图能够同时成立。
    app = work / "Combined"
    app.mkdir()
    combined = app / "Combined.csproj"
    references = "".join(f'<PackageReference Include="{name}" Version="[{version}]"/>'
                         for name in manifest if name != "NexDDD.Templates")
    combined.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
                        '<OutputType>Exe</OutputType></PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>')
    names = [name for name in manifest if name != "NexDDD.Templates"]
    (app / "Program.cs").write_text(
        'using System.Reflection; foreach (var name in new string[] {' + ','.join(map(json.dumps, names)) +
        '}) { var actual = Assembly.Load(name).GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion;'
        'System.Console.WriteLine(name + " " + actual); if (actual.Split((char)43)[0] != "' + version + '") throw new System.Exception(name); }')
    check(combined)

    if not reuse and not clean_only:
        # 更换缓存与模板目录，先安装已归档旧版，保留它再强制解析全部消费项目。
        env.update(NUGET_PACKAGES=str(work / "warm"), DOTNET_CLI_HOME=str(work / "upgrade-home"))
        old = evidence["previousVersion"] = seed(root, work, invoke, preview)
        if preview is not None:
            # 用旧模板生成并运行真实项目，然后仅替换包版本，保留原业务代码和缓存重新运行。
            invoke("new", "nexddd", "-n", "Existing", "-o", "Existing", "--no-update-check")
            project = work / "Existing/Existing.csproj"
            source = project.read_text(encoding="utf-8-sig")
            require(f'Version="[{old}]"' in source, "旧模板未固定旧版包")
            for release in (old, version):
                if release == version:
                    project.write_text(source.replace(f'Version="[{old}]"', f'Version="[{version}]"'), encoding="utf-8")
                invoke("restore", project, "--force", "--configfile", work / "NuGet.config", "-m:1")
                assets = json.loads((project.parent / "obj/project.assets.json").read_bytes())
                require(f"NexDDD.Core/{release}" in assets["libraries"], "原项目未加载预期版本")
                invoke("run", "--project", project, "--no-restore", "-c", "Release")
            evidence["existingProject"] = resolved(project, work / "warm", feed, evidence)
            require(evidence["existingProject"] == evidence["clean"]["WaterWorks"], "原项目升级与全新模板解析图不同")
        # 模板名称相同会产生歧义。只移除旧模板注册，保留全部旧包和还原缓存。
        invoke("new", "uninstall", "NexDDD.Templates")
        invoke("new", "install", target / f"NexDDD.Templates.{version}.nupkg")
        invoke("new", "nexddd", "-n", "Upgrade", "-o", "Upgrade")
        for project in consumers:
            if project.stem == "WaterWorks":
                project = work / "Upgrade/Upgrade.csproj"
            invoke("restore", project, "--force", "--configfile", work / "NuGet.config", "-m:1")
            selection = resolved(project, work / "warm", feed, evidence)
            evidence["upgrade"][project.parent.name] = selection
            expected = "WaterWorks" if project.stem == "Upgrade" else project.parent.name
            require(selection == evidence["clean"][expected], "新旧缓存的解析图不一致")
            if project.stem in {"Combined", "Upgrade", "NexDDD.Samples.Basic", "NexDDD.Samples.MeterIds"}:
                invoke("build", project, "--no-incremental", "--no-restore", "-c", "Release")
                invoke("run", "--project", project, "--no-build", "-c", "Release")
    (target / "SHA256SUMS").write_text("".join(f"{value}  {key}\n" for key, value in evidence["sha256"].items()))
    (target / "packages.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2) + "\n")
    stage(target, output)
    print("候选清单及校验值已生成", output, len(manifest))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", type=Path, help="本次验证的独立输出目录")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--clean-only", action="store_true", help="只验证临时包的干净还原，不作交接")
    mode.add_argument("--local-upgrade-from", type=Path, help="指定带清单的本地 alpha.3 旧包目录，仅作演练，不能交接")
    args = parser.parse_args()
    with TemporaryDirectory() as temp:
        verify(Path(temp), args.run.resolve() if args.run else Path(temp) / "verified", args.clean_only,
               args.local_upgrade_from.resolve() if args.local_upgrade_from else None)
