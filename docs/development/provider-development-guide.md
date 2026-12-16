# 自定义 Provider 开发指南

业务团队可以把实现放在自己的解决方案中。先选择 Core 已公开的契约，再确定最小依赖、生命周期、失败边界和可重复的验收方式。独立包示例见 [Company.NexDDD.Ids](../../v2/samples/Company.NexDDD.Ids/CompanyIds.cs)，消费端见 [Basic](../../v2/samples/NexDDD.Samples.Basic/Program.cs)。

## 1. 只引用 Core

创建 net10.0 类库。将当前评审通过的 NexDDD.Core 候选包和两个官方基础抽象放入内部本地源。当前验证用的是本地预发布包，没有正式发布。独立类库的直接依赖仅一项。

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="NexDDD.Core" Version="[2.0.0-alpha.1]" />
  </ItemGroup>
</Project>
```

仓库内样例使用项目引用方便联调。运行 `bash v2/eng/verify.sh` 会在临时目录将其转换成上面的包引用，隔离缓存、还原、独立 pack，再用另一个项目安装该包。验证器检查 nuspec、DLL 清单和实际还原图。独立项目不需要内部接口、反射、源码复制或修改 Core。需要协作两个组件的事务能力时另建适配包，避免单个 Provider 引入另一个组件。

## 2. 实现与注册

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NexDDD.DependencyInjection;
using NexDDD.Identity;

/// <summary>用运行时的时间有序标识为新实体分配主键。</summary>
public sealed class OrderedIds : IIdGenerator<Guid>
{
    public ValueTask<Guid> NextAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Guid.CreateVersion7());
    }
}

/// <summary>保留随机命名实现，显式替换当前宿主的默认生成器。</summary>
public static class OrderedIdExtensions
{
    public static INexDddBuilder UseOrderedIds(this INexDddBuilder builder)
    {
        builder.AddProvider<IIdGenerator<Guid>, GuidGenerator>("random", ServiceLifetime.Singleton);
        builder.Services.Replace(ServiceDescriptor.Singleton<IIdGenerator<Guid>, OrderedIds>());
        return builder.RequireProvider<IIdGenerator<Guid>>("random");
    }
}
```

在应用中调用 `services.AddNexDDD().UseOrderedIds()`。在最终宿主上执行 ValidateNexDDD。通过 `sp.GetProvider<IIdGenerator<Guid>>()` 获取默认实例，名称为 random 时取保留的命名实例。时间有序标识包含生成时间，不能当作访问凭证。样例中的 long 计数器仅作本进程演示，不能充当生产分布式发号器。

- AddProvider 默认 Scoped，默认与命名注册分离。同一能力同名重复会报错。明确要求更换内置默认值时才使用官方 Replace，确保默认实现只有一个。显式名称缺失时不回退。
- Singleton 只保留线程安全的共享状态。Scoped 保存当前作用域内的上下文和事务。Transient 适合无状态短操作。容器创建的资源由容器释放，外部传入的连接实例由宿主释放。异步资源用异步作用域。禁止在注册扩展内调用 BuildServiceProvider。
- 配置优先用强类型、不可变 Options，在注册时检查必填项、范围和单位。不要从全局静态变量读取租户。消费期限配置可参考 ConsumerOptions。按名称保存独立设置，不能用最后一次配置覆盖其他名称。
- 声明已知依赖用 RequireProvider，可指定名称。跨模块检查实现 INexDddConfigurationCheck。验证过程只检查配置，不连接数据库、不解析依赖租户的处理器。应用开启 ValidateOnBuild 与 ValidateScopes。动态选择名称的策略还须测试运行时的所有分支。

## 3. 运行、故障和诊断

- 传递调用方的 CancellationToken，执行前检查取消。对不支持取消的客户端，已发出的写入不能仅因等待取消就视作未执行。事务回滚和释放必须有独立清理路径。
- 业务冲突与基础设施故障分开处理。并发冲突映射为 ConcurrencyConflictException。发起提交后无法确认结果使用 CommitOutcomeUnknownException。丢失幂等所有权时拒绝旧写入。恢复依据是已核实的业务事实。禁止在结果未决时自动重做。
- 只记录低基数操作名、错误类别、结果和追踪标识。使用 ILogger、ActivitySource 和 Meter。不得记录连接串、凭据、完整请求响应或消息载荷。不要把支付号和租户号当作指标标签。
- 只在可信租户范围内解析业务上下文，保持读取与写入权限独立，事务期间禁止切换租户。自定义数据实现须覆盖更新、删除、批量写以及越权查询的负例。

## 4. 兼容性验收

|范围|至少核对|
|---|---|
|所有 Provider|默认和命名并存、错误名称、重复注册、缺失依赖、作用域释放、取消、两个宿主互不影响|
|标识|Basic 使用安装后的外部包验证默认 v7、命名 v4、取消、两个独立 long 序列。检查包无多余 DLL|
|幂等|在测试项目链接 [StoreContract](../../v2/tests/Contracts/StoreContract.cs) 并传入已配置的 Builder。启用恢复能力时再链接 [ConsumptionContract](../../v2/tests/Contracts/ConsumptionContract.cs)。需有独立隔离存储和可注入时钟|
|数据库|每种驱动独立验证事务、版本、审批范围、批量回滚、SQL 和条件写。不能用内存数据库代替|
|消息|按实际存储和传输分别验证回滚、宕机后恢复、重复投递、组隔离和重试耗尽|

每次变更按 [候选包复验](candidate.md) 从干净目录安装。将内部发行与本地构建分开管理，记录目标 Core 版本和数据库迁移要求。
