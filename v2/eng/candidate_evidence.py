"""在本机校验历史缓存、包解析来源及不可覆盖的交接目录。"""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from zipfile import ZipFile

from candidate_version import version


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def describe(target, root):
    graph = {}
    hashes = {}
    for package in sorted(target.glob("*.nupkg")):
        with ZipFile(package) as archive:
            spec = ET.fromstring(archive.read(next(x for x in archive.namelist() if x.endswith(".nuspec"))))
            graph[spec.findtext(".//{*}id")] = {x.get("id"): x.get("version") for x in spec.findall(".//{*}dependency")}
        hashes[package.name] = digest(package)
    return {"head": subprocess.check_output(["git", "rev-parse", "HEAD"], text=True, cwd=root).strip(),
            "sdk": subprocess.check_output(["dotnet", "--version"], text=True, cwd=root).strip(),
            "version": version, "dependencies": graph, "sha256": hashes, "clean": {}, "upgrade": {}}


def resolved(project, cache, feed, evidence):
    assets = json.loads((project.parent / "obj/project.assets.json").read_text())
    if set(map(Path, assets["packageFolders"])) != {cache}:
        raise ValueError("还原使用了非隔离缓存")
    selected = []
    for identity, entry in assets["libraries"].items():
        if entry["type"] != "package":
            raise ValueError("发现源码引用 " + identity)
        name, actual = identity.split("/")
        if name not in evidence["dependencies"]:
            continue
        if actual != version:
            raise ValueError("意外的框架版本 " + identity)
        location = cache / entry["path"]
        source = json.loads((location / ".nupkg.metadata").read_text())["source"]
        package, = location.glob("*.nupkg")
        if Path(source).resolve() != feed or digest(package) != evidence["sha256"][f"{name}.{version}.nupkg"]:
            raise ValueError("还原来源或包内容不一致 " + identity)
        selected.append(identity)
    if f"NexDDD.Core/{version}" not in selected:
        raise ValueError("未加载目标 Core")
    return sorted(selected)


def seed(root, work, invoke):
    # 只接受与 M6 归档逐字节相符的旧包。模板由 dotnet new 安装，业务包经 NuGet 还原。
    hashes = json.loads((root.parent / "docs/development/M6-results.json").read_text())["checksums"]
    old = next(x for x in hashes if x.startswith("NexDDD.Core."))[len("NexDDD.Core."):-6]
    origin = Path(os.getenv("NEXDDD_HISTORY_FEED", root / "artifacts/candidate" / old))
    references = []
    for file, expected in hashes.items():
        package = origin / file
        if not package.is_file() or digest(package) != expected:
            raise ValueError(f"请将 M6 原始包放入 {origin}，缺失或不匹配 {file}")
        shutil.copy(package, work / "feed")
        name = file.removesuffix(f".{old}.nupkg")
        if name == "NexDDD.Templates":
            invoke("new", "install", work / "feed" / file)
        else:
            references.append(f'<PackageReference Include="{name}" Version="[{old}]"/>')
    project = work / "History.csproj"
    project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
                       '</PropertyGroup><ItemGroup>' + "".join(references) + '</ItemGroup></Project>')
    invoke("restore", project, "--configfile", work / "NuGet.config")
    for name in hashes:
        if name.startswith("NexDDD.Templates."):
            continue
        cached = work / "warm" / name.removesuffix(f".{old}.nupkg").lower() / old / name.lower()
        if digest(cached) != hashes[name]:
            raise ValueError("未成功预热 " + name)
    return old


def stage(target, output):
    # 同一文件系统内先完成暂存。已有非空交接目录不可替换，包括并发交接。
    output.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=output.parent) as tmp:
        staged = Path(tmp) / "ready"
        shutil.copytree(target, staged)
        if output.exists():
            before = {p.name: digest(p) for p in output.iterdir()}
            after = {p.name: digest(p) for p in staged.iterdir()}
            if before != after:
                raise FileExistsError("同版本交接内容不同，请提升版本，禁止覆盖 " + str(output))
            return
        staged.rename(output)
