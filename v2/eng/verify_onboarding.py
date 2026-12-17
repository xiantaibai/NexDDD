"""从空目录按接入指南逐段编译验收。首次接入由开发者在仓库外独立完成。"""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import xml.etree.ElementTree as ET
from candidate_evidence import archived, digest
from candidate_version import version as current
from verify_release import root, require, include_dependencies

guide = root.parent / "docs/development/M8-onboarding.md"


def target_packages(folder):
    info = json.loads((folder / "packages.json").read_text())
    require(info["version"] == current and info["mode"] in ("original", "upgrade"), "目标候选版本或模式不符")
    for name in (root / "eng/candidate-packages.txt").read_text().splitlines():
        file = f"{name}.{current}.nupkg"
        require((folder / file).is_file() and digest(folder / file) == info["sha256"].get(file), "目标包来源或摘要不符 " + name)
    return current, folder, info["sha256"]


def checked_package(path, feed, expected):
    source = Path(json.loads((path / ".nupkg.metadata").read_text())["source"])
    require(source.resolve() == feed.resolve(), "来源未隔离")
    package, = path.glob("*.nupkg")
    require(digest(package) == expected, "候选包摘要不符")


def exercise(work, packages):
    require(not work.is_relative_to(root.parent), "应用须在仓库外")
    feed, cache, app = work / "feed", work / "cache", work / "WaterMeters"
    feed.mkdir()
    version, origin, hashes = packages
    framework = ["NexDDD.Core", "NexDDD.Provider.EntityFrameworkCore"]
    direct = {key: f"[{version}]" for key in framework}
    direct.update({"Microsoft.Extensions.DependencyInjection": "[10.0.16]",
                   "Npgsql.EntityFrameworkCore.PostgreSQL": "[10.0.4]"})
    for name in framework:
        shutil.copy(origin / f"{name}.{version}.nupkg", feed)
    include_dependencies(feed)
    env = dict(os.environ, DOTNET_CLI_HOME=str(work / "home"), NUGET_PACKAGES=str(cache),
               ImportDirectoryBuildProps="false", ImportDirectoryBuildTargets="false")
    subprocess.run(["dotnet", "new", "console", "-n", app.name, "--no-restore"], cwd=work, env=env, check=True)
    parts = re.findall(r"^### `([\w.]+)`\n\n```(?:csharp|xml)\n(.*?)^```$", guide.read_text(), re.S | re.M)
    require([name for name, _ in parts] == ["WaterMeters.csproj", "Domain.cs", "Access.cs", "Register.cs",
                                            "Statement.cs", "Program.cs"], "接入步骤不完整")
    for name, content in parts:
        if name.endswith(".csproj"):
            content = content.replace("[2.0.0-alpha.2]", f"[{version}]")
        (app / name).write_text(content)
    # 在独立进程读取实际加载的程序集版本，不改动历史接入指南。
    program = app / "Program.cs"
    program.write_text(program.read_text() + """
foreach (var name in new[] { "NexDDD.Core", "NexDDD.Provider.EntityFrameworkCore" })
{
    var assembly = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == name);
    var attr = (System.Reflection.AssemblyInformationalVersionAttribute)
        Attribute.GetCustomAttribute(assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute))!;
    Console.WriteLine(JsonSerializer.Serialize(new { name, version = attr.InformationalVersion.Split('+')[0] }));
}
""")
    project = ET.parse(app / "WaterMeters.csproj")
    require(all(node.tag in {"Project", "PropertyGroup", "TargetFramework", "OutputType", "ImplicitUsings",
                             "Nullable", "TreatWarningsAsErrors", "ItemGroup", "PackageReference"}
                for node in project.iter()), "项目存在非预期导入或引用")
    require({n.get("Include"): n.get("Version") for n in project.iter("PackageReference")} == direct, "依赖变化")
    for args in [["restore", "--source", feed], ["build", "--no-restore", "-c", "Release"]]:
        subprocess.run(["dotnet", *args, "-m:1"], cwd=app, env=env, check=True)
    assets = json.loads((app / "obj/project.assets.json").read_text())
    require(set(map(Path, assets["packageFolders"])) == {cache}, "缓存未隔离")
    selected = {}
    for identity, item in assets["libraries"].items():
        require(item["type"] == "package", "存在源码依赖")
        path = cache / item["path"]
        require(Path(json.loads((path / ".nupkg.metadata").read_text())["source"]) == feed, "来源未隔离")
        name, actual = identity.split("/")
        if name.lower().startswith("nexddd."):
            expected = hashes.get(f"{name}.{actual}.nupkg")
            require(name in framework and actual == version, "框架版本不匹配")
            checked_package(path, feed, expected)
            dll = name + ".dll"
            require(digest(path / "lib/net10.0" / dll) == digest(app / "bin/Release/net10.0" / dll), "程序集不符")
            selected[name] = expected
    require(set(selected) == set(framework), "框架依赖缺失")
    run = subprocess.run(["bash", root / "eng/with-database.sh", "postgres", "dotnet",
                          app / "bin/Release/net10.0/WaterMeters.dll"], cwd=app, env=env,
                         text=True, stdout=subprocess.PIPE, check=True)
    lines = [json.loads(line) for line in run.stdout.splitlines()]
    facts = lines[:-2]
    loaded = {r["name"]: r["version"] for r in lines[-2:]}
    require(loaded == dict.fromkeys(framework, version), "实际加载版本不匹配")
    require(facts == [dict(tenant=t, role=r, rows=n, sum=10*n)
                      for t in (11, 22) for r, n in (("auditor", 5), ("restricted", 4))], "权限范围错误")
    return dict(loaded=loaded, guideSha256=digest(guide), direct=direct, original=selected, libraries=sorted(assets["libraries"]),
                isolatedLocalFeed=True, projectReferences=0, facts=facts)


if __name__ == "__main__":
    old = archived(root)
    target = target_packages(Path(sys.argv[2])) if len(sys.argv) > 2 else old
    require(target[0] == current, "版本已变更，请指定本轮候选目录")
    with TemporaryDirectory() as tmp:
        history = exercise(Path(tmp).resolve(), old)
    if target[0] == old[0]:
        require(target[2] == old[2], "同版目标与原包不一致")
        tested = history
    else:
        with TemporaryDirectory() as tmp:
            tested = exercise(Path(tmp).resolve(), target)
    output = json.dumps(dict(history=history, target=tested), indent=2) + "\n"
    if len(sys.argv) > 1:
        Path(sys.argv[1]).write_text(output)
    print(output)
