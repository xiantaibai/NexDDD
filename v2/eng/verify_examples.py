"""从实际模板包及教程创建独立项目，用本地源编译并在临时端口逐项检查博客响应。"""
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET
from tempfile import TemporaryDirectory
from threading import Timer
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import UUID

from candidate_version import version

root = Path(__file__).resolve().parents[1]


# <summary>在测试目录内启动本机进程，检查创建、读取和错误协议，超时或失败时也释放该进程。</summary>
def check_blog(project, env):
    output = project / "server.log"
    with output.open("w", encoding="utf-8") as log:
        with subprocess.Popen(["dotnet", project / f"bin/Release/net10.0/{project.name}.dll",
                               "--urls", "http://127.0.0.1:0"], cwd=project, env=env,
                              text=True, stdout=subprocess.PIPE, stderr=log) as process:
            timeout = Timer(45, process.kill)
            timeout.start()
            try:
                for line in process.stdout:
                    log.write(line)
                    match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", line)
                    if match:
                        break
                else:
                    raise RuntimeError(f"{project.name} 未能在本机启动")
                client = build_opener(ProxyHandler({}))

                # 所有请求都使用本轮新端口，响应错误必须包含可核对的业务错误码和追踪编号。
                def send(path="", body=None, expected=200, code=None):
                    request = Request(match[1] + "/blogs" + path, body.encode() if body is not None else None,
                                      headers={"Content-Type": "application/json; charset=utf-8"})
                    try:
                        response = client.open(request, timeout=5)
                    except HTTPError as error:
                        response = error
                    with response:
                        result = json.load(response)
                        if response.status != expected or code and (result["code"] != code or not result["traceId"]):
                            raise RuntimeError(f"{project.name} 返回的状态或错误协议与示例不符")
                        return result

                key = send(body='{"name":"  开发笔记  ","code":"dev-notes"}')
                if not UUID(key).int or send("/" + key) != dict(id=key, name="开发笔记", code="dev-notes"):
                    raise RuntimeError("查询结果与创建的博客不一致")
                send(body='{"name":"","code":"dev-notes"}', expected=400, code="Input.Invalid")
                send(body='{"name":', expected=400, code="Input.Malformed")
                send(body='{"name":"demo","code":"admin"}', expected=422, code="Blog.ReservedCode")
                send("/00000000-0000-0000-0000-000000000000", expected=404, code="Resource.Missing")
            finally:
                timeout.cancel()
                if process.poll() is None:
                    process.terminate()
    print(project.name, "创建、查询、验证、绑定、业务拒绝和未找到均通过。")


# <summary>按使用说明中的章节和文件顺序还原教程，代码块缺失或意外增加时拒绝猜测。</summary>
def tutorial(project):
    text = (root.parent / "docs/使用说明.md").read_text(encoding="utf-8")
    sections = re.split(r'<a name="([^"]+)"></a>', text)
    sections = dict(zip(sections[1::2], sections[2::2]))

    # 只选取当前教程中应写入源文件的 C# 片段。
    def code(name):
        return re.findall(r"^```csharp\n(.*?)^```$", sections[name], re.S | re.M)

    program, = code("template")
    domain, = code("domain")
    command, = code("command")
    query, = code("query")
    subscriber, routes = code("events")
    for name, source in {"Program": program + routes, "Blog": domain, "CreateBlog": command,
                         "GetBlog": query + subscriber}.items():
        (project / f"{name}.cs").write_text(source, encoding="utf-8")


# <summary>在独立的模板目录、用户目录、包源和缓存中核对新旧两个模板及教程，禁止回退到源码引用。</summary>
def verify_examples(feed):
    with TemporaryDirectory() as temp:
        work = Path(temp).resolve()
        env = dict(os.environ, DOTNET_CLI_HOME=str(work / "cli"), NUGET_PACKAGES=str(work / "cache"),
                   DOTNET_ENVIRONMENT="Production", ASPNETCORE_ENVIRONMENT="Production",
                   DOTNET_CLI_UI_LANGUAGE="en-US", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true")
        config = work / "NuGet.config"
        tree = ET.Element("configuration")
        sources = ET.SubElement(tree, "packageSources")
        ET.SubElement(sources, "clear")
        ET.SubElement(sources, "add", key="local", value=str(feed.resolve()))
        ET.ElementTree(tree).write(config, encoding="utf-8")

        # 子进程必须使用本轮的临时缓存和配置。
        def dotnet(*args):
            subprocess.run(["dotnet", *args], cwd=work, env=env, check=True)

        dotnet("new", "install", feed / f"NexDDD.Templates.{version}.nupkg")
        for template, name in [("nexddd-api", "BlogDemo"), ("nexddd", "StoreDemo"), ("web", "GuideDemo")]:
            project = work / name
            is_guide = template == "web"
            dotnet("new", template, "-n", name, "-o", project, *(["--no-restore"] if is_guide else []))
            if is_guide:
                dotnet("add", project, "package", "NexDDD.Web", "--version", version, "--no-restore")
                tutorial(project)
            dotnet("restore", project, "--configfile", config)
            dotnet("build", project, "--no-restore", "-c", "Release", "-m:1")
            assets = json.loads((project / "obj/project.assets.json").read_bytes())
            expected = {"NexDDD.Core"} if template == "nexddd" else {"NexDDD.Core", "NexDDD.Web"}
            if ({n for n in assets["libraries"] if n.startswith("NexDDD.")} != {f"{n}/{version}" for n in expected}
                    or any(info["type"] != "package" for info in assets["libraries"].values())):
                raise RuntimeError(f"{template} 的本地还原图不匹配")
            if template == "nexddd":
                dotnet("run", "--project", project, "--no-build", "-c", "Release")
            else:
                check_blog(project, env)
