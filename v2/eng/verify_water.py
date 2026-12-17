"""在仓库外重建独立水电表应用。只打包应用自己的源文件，绝不引入 Trading 或框架源码。"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from candidate_evidence import archived, digest, resolved
from candidate_version import version
from verify_release import root, include_dependencies, require
from verify_onboarding import target_packages


def build(work, packages):
    require(not work.is_relative_to(root.parent), "独立工程须在仓库外")
    actual, origin, hashes = packages
    require(actual == version, "必须使用本轮版本")
    cache, feed, app = work / "cache", work / "feed", work / "WaterMeters"
    app.mkdir()
    feed.mkdir()
    names = ["NexDDD.Core", "NexDDD.Provider.EntityFrameworkCore", "NexDDD.Provider.Cap",
             "NexDDD.Provider.Cap.PostgreSql", "NexDDD.Provider.Redis"]
    for name in names:
        shutil.copy(origin / f"{name}.{version}.nupkg", feed)
    include_dependencies(feed)
    # 此目录是试点本身的归档。初次接入在空白外部工作区完成，回放无需生成或改写示例项目。
    source = root / "tests/WaterMeters"
    for file in source.glob("*.cs*"):
        if file.suffix in (".cs", ".csproj"):
            shutil.copyfile(file, app / file.name)
    project = app / "WaterMeters.csproj"
    require(all(x not in project.read_text() for x in ("ProjectReference", "<Import", "<Compile", "Trading")), "项目边界")
    env = dict(os.environ, NUGET_PACKAGES=str(cache), DOTNET_CLI_HOME=str(work/"home"), DOTNET_NOLOGO="1",
               ImportDirectoryBuildProps="false", ImportDirectoryBuildTargets="false")
    subprocess.run(["dotnet", "build", project, "-c", "Release", "-m:1", "--source", feed, f"-p:NexVersion={version}"],
                   cwd=app, env=env, check=True)
    assets = json.loads((app / "obj/project.assets.json").read_text())
    selected = resolved(project, cache, feed, {"dependencies": names, "sha256": hashes})
    require(selected == sorted(f"{name}/{version}" for name in names), "组件不匹配")
    output = app / "bin/Release/net10.0"
    for identity, entry in assets["libraries"].items():
        path = cache / entry["path"]
        require(Path(json.loads((path / ".nupkg.metadata").read_text())["source"]) == feed, "外部源")
        name = identity.split("/")[0]
        if name.lower().startswith("nexddd."):
            require(name in names and digest(output / f"{name}.dll") == digest(path / f"lib/net10.0/{name}.dll"),
                    "框架 DLL 不符")
    graph = {name: sorted(item.get("dependencies", {})) for name, item in assets["targets"]["net10.0"].items()}
    return output / "WaterMeters.dll", dict(version=version, isolated=True, projectReferences=0,
        direct=sorted(assets["project"]["frameworks"]["net10.0"]["dependencies"]), graph=graph,
        sha256={n: hashes[f"{n}.{version}.nupkg"] for n in names})


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("mode", choices=["functional", "unique", "comparison", "smoke", "limits"])
    parser.add_argument("output", type=Path)
    parser.add_argument("--packages", type=Path)
    args = parser.parse_args()
    path = args.output.resolve()
    path.parent.mkdir(parents=True, exist_ok=True)
    packages = target_packages(args.packages.resolve()) if args.packages else archived(root)
    with TemporaryDirectory() as tmp:
        dll, graph = build(Path(tmp).resolve(), packages)
        (path.with_suffix(".dependencies.json")).write_text(json.dumps(graph, indent=2) + "\n")
        subprocess.run(["bash", "eng/with-messaging.sh", "bash", "eng/with-redis.sh",
                        "dotnet", dll, args.mode, path], cwd=root, env=dict(os.environ, NEXDDD_PILOT="1"), check=True)
