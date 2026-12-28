"""用全新的本地包源和缓存验证 Basic，避免误用旧包或仓库内的项目引用。"""

import json
from candidate_version import version
from verify_examples import verify_examples
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import ZipFile


def dotnet(*args):
    subprocess.run(["dotnet", *args], check=True)


def check(condition, message):
    if not condition:
        raise SystemExit(message)


def verify(work):
    feed = work / "feed"
    dotnet("pack", "src/NexDDD.Core", "--no-build", "-c", "Release", "-o", feed)
    packages = list(feed.glob("*.nupkg"))
    check(len(packages) == 1, f"预期仅发布 Core，实际为 {packages}")
    package = packages[0]
    name = "NexDDD.Core"
    di = "Microsoft.Extensions.DependencyInjection.Abstractions"
    logging = "Microsoft.Extensions.Logging.Abstractions"
    with ZipFile(package) as archive:
        spec = ET.fromstring(archive.read(f"{name}.nuspec"))
        check(spec.findtext(".//{*}id") == name and spec.findtext(".//{*}version") == version, "包名或预发布版本错误")
        check([p for p in archive.namelist() if p.endswith(".dll")] == [f"lib/net10.0/{name}.dll"],
              "核心包内程序集不符合预期")
        check({d.get("id") for d in spec.iterfind(".//{*}dependency")} == {di, logging}, "包依赖不符合允许清单")

    # 仅复制本次还原的官方包。外部扩展也必须在仓库之外打包。
    assets = json.loads(Path("samples/NexDDD.Samples.Basic/obj/project.assets.json").read_text())
    allowed = {di, logging, "Microsoft.Extensions.DependencyInjection"}
    dependencies = {}
    for key, dependency in assets["libraries"].items():
        if dependency["type"] != "package":
            continue
        identity, resolved = key.split("/")
        check(identity in allowed, f"示例出现未声明的依赖 {key}")
        dependencies[identity] = resolved
        source = next(Path(d) / dependency["path"] for d in assets["packageFolders"]
                      if (Path(d) / dependency["path"]).exists())
        official, = source.glob("*.nupkg")
        shutil.copy(official, feed)

    config = work / "NuGet.config"
    config.write_text('<configuration><packageSources><clear/><add key="local" value="feed"/>'
                      '</packageSources></configuration>')
    extension = "Company.NexDDD.Ids"
    for sample in [extension, "NexDDD.Samples.Basic"]:
        app = work / sample
        shutil.copytree(Path("samples") / sample, app, ignore=shutil.ignore_patterns("bin", "obj"))
        project, = app.glob("*.csproj")
        root = ET.parse(project)
        for reference in root.findall(".//ProjectReference"):
            identity = Path(reference.get("Include")).stem
            check(identity in {extension, name}, f"意外的项目引用 {identity}")
            reference.tag = "PackageReference"
            reference.attrib = {"Include": identity, "Version": f"[{version}]"}
        for reference in root.iter("PackageReference"):
            if not reference.get("Version"):
                reference.set("Version", dependencies[reference.get("Include")])
        properties = ET.SubElement(root.getroot(), "PropertyGroup")
        for key, value in {"TargetFramework": "net10.0", "ImplicitUsings": "enable",
                           "Nullable": "enable", "Version": version}.items():
            ET.SubElement(properties, key).text = value
        root.write(project, encoding="utf-8")
        dotnet("restore", project, "--configfile", config, "--packages", work / "cache")
        restored = json.loads((app / "obj/project.assets.json").read_text())["libraries"]
        expected = {f"{name}/{version}", f"{di}/{dependencies[di]}", f"{logging}/{dependencies[logging]}"}
        if sample != extension:
            expected.update(f"{i}/{v}" for i, v in dependencies.items())
            expected.add(f"{extension}/{version}")
        check(set(restored) == expected and all(v["type"] == "package" for v in restored.values()),
              f"消费端还原图异常 {list(restored)}")
        if sample == extension:
            dotnet("pack", project, "-c", "Release", "--no-restore", "-o", feed)
            with ZipFile(feed / f"{extension}.{version}.nupkg") as custom:
                spec = ET.fromstring(custom.read(f"{extension}.nuspec"))
                check([d.get("id") for d in spec.iterfind(".//{*}dependency")] == [name],
                      "外部 Provider 的唯一直接包依赖应为 Core")
                check([item for item in custom.namelist() if item.endswith(".dll")] ==
                      [f"lib/net10.0/{extension}.dll"], "外部 Provider 不得嵌入框架程序集")
        else:
            dotnet("run", "--project", project, "-c", "Release", "--no-restore")
    print("已验证隔离包", package.name)
    for project in ("src/NexDDD.Web", "templates/NexDDD.Templates"):
        dotnet("pack", project, "--no-build", "-c", "Release", "-o", feed)
    verify_examples(feed)


with TemporaryDirectory() as directory:
    verify(Path(directory))
