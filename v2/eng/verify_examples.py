"""从实际模板包及教程创建独立项目，用本地源编译并在临时端口逐项检查博客响应。"""
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET
from tempfile import TemporaryDirectory
from threading import Timer
from time import monotonic
from urllib.error import HTTPError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import UUID

from candidate_version import version

root = Path(__file__).resolve().parents[1]


# <summary>在测试目录内启动本机进程，检查创建、读取和错误协议，超时或失败时也释放该进程。</summary>
def check_blog(project, env, *, database=False, idempotent=False, hello=False, previous=None, guide=False):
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

                if hello:
                    with client.open(match[1] + "/hello/NexDDD", timeout=5) as response:
                        if response.read().decode("utf-8").strip('"') != "你好，NexDDD":
                            raise RuntimeError("首个查询与教程不符")
                    print("首个查询示例通过。")
                    return

                # 所有请求都使用本轮新端口，响应错误必须包含可核对的业务错误码和追踪编号。
                def send(path="", body=None, expected=200, code=None):
                    if idempotent and body and body.endswith("}"):
                        payload = json.loads(body)
                        payload.setdefault("requestId", "try-001")
                        body = json.dumps(payload)
                    request = Request(match[1] + "/blogs" + path, body.encode() if body is not None else None,
                                      headers={"Content-Type": "application/json; charset=utf-8"})
                    try:
                        response = client.open(request, timeout=5)
                    except HTTPError as error:
                        response = error
                    with response:
                        result = json.load(response)
                        if expected is None:
                            return response.status, result
                        if response.status != expected or code and (result["code"] != code or not result["traceId"]):
                            raise RuntimeError(f"{project.name} 返回的状态或错误协议与示例不符")
                        return result

                if previous:
                    if send("/" + previous) != dict(id=previous, name="开发笔记", code="dev-notes"):
                        raise RuntimeError("重启后读取结果不符")
                    print(project.name, "重启后数据仍可读取。")
                    return
                key = send(body='{"name":"  开发笔记  ","code":"dev-notes"}')
                if not UUID(key).int or send("/" + key) != dict(id=key, name="开发笔记", code="dev-notes"):
                    raise RuntimeError("查询结果与创建的博客不一致")
                send(body='{"name":"","code":"dev-notes"}', expected=400, code="Input.Invalid")
                send(body='{"name":', expected=400, code="Input.Malformed")
                send(body='{"requestId":"reserved","name":"demo","code":"admin"}', expected=422, code="Blog.ReservedCode")
                send("/00000000-0000-0000-0000-000000000000", expected=404, code="Resource.Missing")
                if database:
                    if idempotent:
                        send(body='{"name":"开发笔记","code":"dev-notes"}', expected=409, code="Idempotency.Completed")
                        send(body='{"name":"另一个名字","code":"dev-notes"}', expected=409, code="Idempotency.Conflict")
                    if guide:
                        # 手写版只承诺顺序预查，真正的并发映射由下方三种数据库模板单独验证。
                        send(body='{"requestId":"another","name":"重名","code":"dev-notes"}',
                             expected=422, code="Blog.CodeTaken")
                        return key
                    from concurrent.futures import ThreadPoolExecutor

                    # 两个独立请求争用同一短码，允许任意一个先完成。
                    def compete(index):
                        return send(body=json.dumps(dict(requestId=f"race-{index}", name="并发", code="same-code")),
                                    expected=None)

                    with ThreadPoolExecutor(max_workers=2) as pool:
                        (ok, winner), (status, conflict) = sorted(pool.map(compete, range(2)))
                    if (ok, status) != (200, 422) or conflict["code"] != "Blog.CodeTaken" or not conflict["traceId"]:
                        raise RuntimeError("唯一短码冲突未映射为规定的业务错误")
                    if send("/" + winner)["code"] != "same-code":
                        raise RuntimeError("短码竞争的成功方未持久化")
            finally:
                if process.poll() is None:
                    process.terminate()
                process.wait(timeout=10)
                timeout.cancel()
    print(project.name, "创建、查询、验证、绑定、业务拒绝和未找到均通过。")
    return key


# <summary>按使用说明中的章节和文件顺序还原教程，代码块缺失或意外增加时拒绝猜测。</summary>
def tutorial(project, hello=False, relational=False, retry=False):
    text = (root.parent / "docs/使用说明.md").read_text(encoding="utf-8")
    sections = re.split(r'<a name="([^"]+)"></a>', text)
    sections = dict(zip(sections[1::2], sections[2::2]))

    # 只选取当前教程中应写入源文件的 C# 片段。
    def code(name):
        return re.findall(r"^```csharp\n(.*?)^```$", sections[name], re.S | re.M)

    if hello:
        first, = code("first-query")
        (project / "Program.cs").write_text(first, encoding="utf-8")
        return
    program, = code("manual-blog")
    domain, = code("domain")
    command, = code("command")
    query, = code("query")
    subscriber, routes = code("events")
    sources = {"Program": program + routes, "Blog": domain, "CreateBlog": command,
               "GetBlog": query, "IndexBlog": subscriber}
    if relational:
        # 按第 08、10 节给出的替换点从零构建项目，保留正文中的实际代码和路由。
        db, imports, registration, schema, writer, reader, event_policy = code("database")
        command = command.split("/// <summary>创建博客聚合")[0].replace(
            "using NexDDD.DomainEvents;", "using NexDDD.Repositories;\nusing NexDDD.Domain;") + writer
        query = query.split("/// <summary>只读取事件")[0].replace("using System.Collections.Concurrent;", "") + reader
        prefix = program.split("builder.Services.AddSingleton")[0].replace(
            "using System.Collections.Concurrent;", "using NexDDD.DomainEvents;")
        # 仅隔离数据库名称，避免模板项目和手写项目互用表结构。
        registration = registration.replace('"nexddd_test"', '"nexddd_guide_retry"' if retry else '"nexddd_guide"')
        if retry:
            policy, configure, *_ = code("advanced")
            sources["BlogPolicy"] = policy
            imports += "using NexDDD.Idempotency;\n"
            registration += configure
            db = db.replace("model.ConfigureNexDDD();", "model.ConfigureNexDDD();\n        model.ConfigureDatabaseIdempotency();")
            command = command.replace("record CreateBlogCommand(",
                                      "record CreateBlogCommand(\n    [property: Required, MaxLength(64)] string RequestId,")
        sources.pop("IndexBlog")
        sources.update(BlogDb=db, CreateBlog=command, GetBlog=query,
                       Program=imports + prefix + registration + event_policy +
                       "var app = builder.Build();\n" + schema + "app.UseNexDDD();\n" + routes)
    for name, source in sources.items():
        (project / f"{name}.cs").write_text(source, encoding="utf-8")


# <summary>在独立的模板目录、用户目录、包源和缓存中核对新旧两个模板及教程，禁止回退到源码引用。</summary>
def verify_examples(feed, engine=None):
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
        cases = [("nexddd-api", "BlogDemo"), ("nexddd", "StoreDemo"), ("web", "GuideDemo"), ("web", "Hello")]
        if engine:
            cases = [("nexddd-api", "PersistedBlog"), ("nexddd-api", "RetryBlog")]
            if engine == "postgres":
                cases += [("web", "GuideDatabase"), ("web", "GuideRetry")]
        for template, name in cases:
            started = monotonic()
            project = work / name
            is_guide = template == "web"
            options = ["--no-restore"] if is_guide else []
            retry = name in ("RetryBlog", "GuideRetry")
            if engine and not is_guide:
                options += ["--database", engine]
                if retry:
                    options.append("--idempotency")
            dotnet("new", template, "-n", name, "-o", project, "--no-update-check", *options)
            if is_guide:
                dotnet("add", project, "package", "NexDDD.Web", "--version", version, "--no-restore")
                if engine:
                    driver = "Npgsql.EntityFrameworkCore.PostgreSQL"
                    driver_version = next(item.get("Version") for item in
                                          ET.parse(root / "Directory.Packages.props").iter("PackageVersion")
                                          if item.get("Include") == driver)
                    dotnet("add", project, "package", "NexDDD.Provider.EntityFrameworkCore",
                           "--version", version, "--no-restore")
                    dotnet("add", project, "package", driver, "--version", driver_version, "--no-restore")
                tutorial(project, name == "Hello", bool(engine), retry)
            dotnet("restore", project, "--configfile", config, "-warnaserror:NU1603")
            dotnet("build", project, "--no-restore", "-c", "Release", "-m:1")
            assets = json.loads((project / "obj/project.assets.json").read_bytes())
            expected = {"NexDDD.Core"} if template == "nexddd" else {"NexDDD.Core", "NexDDD.Web"}
            if engine:
                expected.add("NexDDD.Provider.EntityFrameworkCore")
                drivers = {"postgres": "Npgsql.EntityFrameworkCore.PostgreSQL", "mysql": "MySql.EntityFrameworkCore",
                           "sqlserver": "Microsoft.EntityFrameworkCore.SqlServer"}
                versions = {i.get("Include"): i.get("Version") for i in
                            ET.parse(root / "Directory.Packages.props").iter("PackageVersion")}
                picked = {d for d in drivers.values() if f"{d}/{versions[d]}" in assets["libraries"]}
                if picked != {drivers[engine]}:
                    raise RuntimeError(f"{engine} 项目的驱动版本或选择不匹配")
                if engine == "sqlserver" and "System.Configuration.ConfigurationManager/10.0.8" not in assets["libraries"]:
                    raise RuntimeError("SQL Server 模板未还原已验证的配置依赖")
            if ({n for n in assets["libraries"] if n.startswith("NexDDD.")} != {f"{n}/{version}" for n in expected}
                    or any(info["type"] != "package" for info in assets["libraries"].values())):
                raise RuntimeError(f"{template} 的本地还原图不匹配")
            if template == "nexddd":
                dotnet("run", "--project", project, "--no-build", "-c", "Release")
            else:
                if engine:
                    settings = env
                    if not is_guide:
                        settings = dict(env, ConnectionStrings__Blog=test_connection(engine, retry))
                        for _ in range(2):
                            subprocess.run(["dotnet", project / f"bin/Release/net10.0/{name}.dll", "--migrate"],
                                           cwd=project, env=settings, check=True, timeout=60, stdout=subprocess.DEVNULL)
                    key = check_blog(project, settings, database=True, idempotent=retry, guide=is_guide)
                    check_blog(project, settings, previous=key)
                else:
                    check_blog(project, env, hello=name == "Hello")
            elapsed = monotonic() - started
            print(f"从生成到运行核对 {name} {elapsed:.2f} 秒", flush=True)
            if engine is None and elapsed > 300:
                raise RuntimeError(f"{name} 使用本地包从生成到运行超过五分钟")


# <summary>只连接隔离脚本的本机映射端口，两个模板变体分别使用独立数据库。</summary>
def test_connection(engine, retry):
    port = int(os.environ["NEXDDD_TEST_PORT"])
    password = os.environ["NEXDDD_TEST_PASSWORD"]
    if not password or engine != os.environ["NEXDDD_ENGINE"] or not 0 < port <= 65535:
        raise RuntimeError("隔离数据库参数不完整")
    address = {"postgres": f"Host=127.0.0.1;Port={port};Username=postgres",
               "mysql": f"Server=127.0.0.1;Port={port};User ID=root",
               "sqlserver": f"Server=127.0.0.1,{port};User ID=sa;TrustServerCertificate=True"}[engine]
    name = "nexddd_retry" if retry else "nexddd_test"
    return f"{address};Database={name};Password={password}"
