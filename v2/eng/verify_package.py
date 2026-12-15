"""用全新的本地包源和缓存验证 Basic，避免误用旧包或仓库内的项目引用。"""

import json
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
    dotnet("pack", "NexDDD.slnx", "--no-build", "-c", "Release", "-o", feed)
    packages = list(feed.glob("*.nupkg"))
    check(len(packages) == 1, f"预期仅发布 Core，实际为 {packages}")
    package = packages[0]
    name = "NexDDD.Core"
    di = "Microsoft.Extensions.DependencyInjection.Abstractions"
    with ZipFile(package) as archive:
        spec = ET.fromstring(archive.read(f"{name}.nuspec"))
        version = spec.findtext(".//{*}version")
        check(spec.findtext(".//{*}id") == name and version.startswith("2.0.0-"), "包名或预发布版本错误")
        check([p for p in archive.namelist() if p.endswith(".dll")] == [f"lib/net10.0/{name}.dll"],
              "核心包内程序集不符合预期")
        check([d.get("id") for d in spec.iterfind(".//{*}dependency")] == [di], "包依赖不符合允许清单")

    # 从刚刚完成的还原图获取官方依赖的确切版本，消费端只访问本地目录。
    assets = json.loads(Path("src/NexDDD.Core/obj/project.assets.json").read_text())
    dependency, = assets["libraries"].values()
    source, = (Path(root) / dependency["path"] for root in assets["packageFolders"]
               if (Path(root) / dependency["path"]).exists())
    official, = source.glob("*.nupkg")
    shutil.copy(official, feed)

    app = work / "Basic"
    shutil.copytree("samples/NexDDD.Samples.Basic", app, ignore=shutil.ignore_patterns("bin", "obj"))
    project, = app.glob("*.csproj")
    root = ET.parse(project)
    reference, = root.iter("ProjectReference")
    reference.tag = "PackageReference"
    reference.attrib = {"Include": name, "Version": f"[{version}]"}
    properties = root.find("PropertyGroup")
    for key, value in {"TargetFramework": "net10.0", "ImplicitUsings": "enable", "Nullable": "enable"}.items():
        ET.SubElement(properties, key).text = value
    root.write(project, encoding="utf-8")
    config = work / "NuGet.config"
    config.write_text('<configuration><packageSources><clear/><add key="local" value="feed"/>'
                      '</packageSources></configuration>')
    dotnet("restore", project, "--configfile", config, "--packages", work / "cache")
    restored = json.loads((app / "obj/project.assets.json").read_text())["libraries"]
    expected = {f"{name}/{version}", *assets["libraries"]}
    check(set(restored) == expected and all(v["type"] == "package" for v in restored.values()),
          f"消费端还原图异常 {list(restored)}")
    dotnet("run", "--project", project, "-c", "Release", "--no-restore")
    output = Path("artifacts/packages")
    output.mkdir(parents=True, exist_ok=True)
    print("已验证", shutil.copy(package, output))


with TemporaryDirectory() as directory:
    verify(Path(directory))
