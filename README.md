# NexDDD 2.0

NexDDD 是面向 .NET 10 的轻量级领域驱动设计框架。用一个 Core 包就能建立领域模型、分发命令与查询、处理本地事件。Web、数据库、缓存与消息组件按需接入。

**[五分钟写一个查询](docs/使用说明.md#first-query)** · [使用说明](docs/使用说明.md) · [示例源码](v2/samples/) · 预览版 `2.0.0-rc.1`（[10 个包](v2/eng/candidate-packages.txt)，仅供本地验证，尚未公开发布）

## 整体架构

箭头表示调用与数据流向。实线展示基本读写流程，虚线表示按需启用的组件。

```mermaid
flowchart TB
    App["业务入口 · ASP.NET Core / 控制台 / 消息消费者"]
    subgraph Core["NexDDD.Core"]
        Dispatch["命令与查询分发"]
        Pipeline["命令管线 · 授权、验证、幂等、按需排队、锁、工作单元"]
        Events["本地领域事件"]
        Dispatch -->|SendAsync| Pipeline
    end
    subgraph Business["业务代码"]
        Write["命令处理器"] --> Domain["聚合根 · 实体 · 值对象"]
        Read["查询处理器"] --> View["读模型 / DTO"]
        Subscriber["事件处理器"]
    end
    App --> Dispatch
    Pipeline --> Write
    Dispatch -->|QueryAsync| Read
    Domain -->|Raise| Events --> Subscriber
    Pipeline -.-> Redis["Redis · 分布式锁"]
    Write -.-> EF["EF Core · 仓储与事务"]
    Read -.-> EF
    Subscriber -.-> Outbox["事务发件箱 · CAP"]
    EF -.-> DB[("数据库")]
    Outbox -.-> MQ["消息队列"]
```

框架保留 CQRS，命令和查询可以共用一个数据库。内存示例用领域事件更新读模型。接入 EF Core 后，工作单元先在事务内写入变更，再分发本地事件，最后由最外层统一提交。

## 运行博客 API

在仓库根目录打开终端。使用 [.NET SDK 10.0.405 或同一功能带的更新补丁](v2/global.json)，首次还原需要访问 NuGet。数据保存在内存，无需数据库、Redis 或 Docker。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Blog.Api -c Release --no-launch-profile -- --urls http://127.0.0.1:5189
```

在另一个终端按[快速开始](docs/使用说明.md#quickstart)调用 `POST /blogs` 和 `GET /blogs/{id}`。返回的名称应为“开发笔记”。示例通过 `builder.Services.AddNexDDDWeb<CreateBlogHandler>()` 注册框架，在路由前调用 `app.UseNexDDD()`。

[用 nexddd-api 模板新建项目](docs/使用说明.md#template) · [生成数据库项目](docs/使用说明.md#database-template) · [更多示例](docs/使用说明.md#samples)

2.0 使用 [v2/NexDDD.slnx](v2/NexDDD.slnx)。根目录的 `NexDDD.Framework.sln` 对应 1.x。参见[版本迁移与验证](docs/使用说明.md#versions)。
