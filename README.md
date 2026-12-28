# NexDDD 2.0

NexDDD 是面向 .NET 10 的轻量级领域驱动设计框架。用一个 Core 包就能建立领域模型、分发命令与查询、处理本地事件。Web、数据库、缓存与消息组件按需接入。

**[使用说明](docs/使用说明.md)** · [示例源码](v2/samples/) · 预览版 `2.0.0-alpha.3`（[10 个包](v2/eng/candidate-packages.txt)，尚未公开发布）

## 整体架构

箭头表示调用与数据流向。实线展示基本读写流程，虚线表示按需启用的组件。

```mermaid
flowchart TB
    App["业务入口 · ASP.NET Core / 控制台 / 消息消费者"]
    subgraph Core["NexDDD.Core"]
        Dispatch["命令与查询分发"]
        Pipeline["命令管线 · 授权、验证、幂等、锁、工作单元"]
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

## 运行第一个例子

安装 [.NET SDK 10.0.405 或同一功能带的更新补丁](v2/global.json)。从仓库根目录运行，首次还原需要访问 NuGet。这个例子只使用内存。

```sh
cd v2
dotnet run --project samples/NexDDD.Samples.Inventory -c Release
```

领用 3 只水表后余量为 7。随后两次无效领用都被拒绝，余量仍为 7。

接下来按 **[创建博客 API](docs/使用说明.md#quickstart)** 完成一次 POST 和 GET，或直接查看 [数据库接入](docs/使用说明.md#database) 和 [更多示例](docs/使用说明.md#samples)。

2.0 的解决方案是 [v2/NexDDD.slnx](v2/NexDDD.slnx)。根目录的 `NexDDD.Framework.sln` 对应 1.x。
