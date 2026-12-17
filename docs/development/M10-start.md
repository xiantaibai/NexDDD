# 第一次从本地包运行水电表档案

在 Linux 空目录准备 .NET SDK 10.0.405、Bash 和 sha256sum。数据库路线另需 OpenSSL、本机 Docker 与 postgres:17-alpine 镜像。两条路线均不需要消息服务。下面从仓库根目录或独立试用附件解压根目录执行。仅使用合成身份、新目录及一次性数据库。

## 选择一条路线

业务开发者只需一份已核验的本地目录。将 FEED 指向其中直接存放 nupkg 的绝对路径。文件名区分大小写。只准备相应路线清单里的包即可。框架包来自 M7 的 2.0.0-alpha.2 原件，其余来自组织可信源。对照 [内存清单](../../v2/tests/MeterRegistry/memory.sha256) 或 [数据库清单](../../v2/tests/MeterRegistry/database.sha256) 检查文件名和 SHA-256。没有原件时找维护者领取，避免同版本重新打包。

```bash
export FEED=/absolute/path/to/offline-feed
bash v2/tests/MeterRegistry/start.sh memory
```

输出“已创建并查询商品 水表。”即已完成一次命令和查询。该路线从已归档模板创建项目。想维护档案可以直接执行下面的命令，不必先安装模板。

```bash
export FEED=/absolute/path/to/offline-feed
bash v2/tests/MeterRegistry/start.sh database
```

输出“首笔建档与查询通过”“同版本双写仅一次成功，另一笔版本冲突”“档案黑盒通过 85”。启动脚本核对清单，新建工作目录和空缓存，将 [Common](../../v2/tests/MeterRegistry/Common/)、[Nex](../../v2/tests/MeterRegistry/Nex/)、[Tests](../../v2/tests/MeterRegistry/Tests/) 的必要文件平铺到 app，使用明确的本地源还原后编译。每次运行均生成新目录，可打开输出的 app 和 checks.json。数据库由 [隔离脚本](../../v2/eng/with-database.sh) 启动和回收。脚本只接受本机随机端口，凭据由脚本临时生成。请勿替换为已有数据库。

## 先读哪几行

1. 从 [Domain.cs](../../v2/tests/MeterRegistry/Nex/Domain.cs) 看改名和停用规则。Version 与 TenantId 保留私有设置，编号在租户内唯一。领域不需要 EF。
2. 在 [Setup.cs](../../v2/tests/MeterRegistry/Nex/Setup.cs) 通过 AddNexDDD、AddMultiTenancy 和 AddEntityFrameworkCore 配置。ITenantAccess 判断能否进入租户，IDataRule 过滤商户，数据库把写权限所用 Merchant 放进并发条件。它们需要分别注册。Run 在每次请求中先绑定可信操作人和租户，再解析应用服务。示例 User 仅供测试，业务系统应从已验证身份取得，禁止接受客户端自报权限。
3. [Registry.cs](../../v2/tests/MeterRegistry/Nex/Registry.cs) 用默认仓储加载修改对象，在工作单元内显式 Update 和 CompleteAsync。详情走只读仓储。遇到 Conflict 重新读取并交由用户确认，不能盲目覆盖新版本。Duplicate 只代表已识别的表号索引冲突。提交结果未知时先核实持久化结果。
4. [Lookup.cs](../../v2/tests/MeterRegistry/Nex/Lookup.cs) 先限制范围，再做筛选、排序、投影。需要总数用 Page，继续加载用 Slice，导出在作用域内异步枚举。分组留给 EF。表号是同一租户的唯一次序键。

下例可放在示例宿主完成建库之后单独试用，选择未被测试占用的表号。services、owner 和 start 来自 [Program.cs](../../v2/tests/MeterRegistry/Tests/Program.cs)。不要在原黑盒用例建档前混入额外记录。

```csharp
var id = await Setup.Run(services, owner, 11, sp =>
    sp.GetRequiredService<Registry>().Create("911", "A", "楼梯间", start));
var card = await Setup.Run(services, owner, 11, sp =>
    sp.GetRequiredService<Lookup>().Find(id));
Console.WriteLine(card!.Version);
```

## 给所有查询增加一个条件

以已验证的表名前缀为例。在 [Filter](../../v2/tests/MeterRegistry/Common/Contracts.cs) 的最后加 `string? NamePrefix = null`，在 Lookup.Filtered 的链中加下面这一行。最终示例已经包含两处改动。

```csharp
.WhereIf(f.NamePrefix != null, x => x.Name.StartsWith(f.NamePrefix!))
```

用 `filter with { NamePrefix = "表00" }` 重新查询。测试中的管理员能看到 002、003、004，受限商户只能看到 003、004。试着先删掉这一行再运行，named-page 应失败。恢复后再次运行。编辑解压目录的 Nex 源文件可直接重跑 start.sh。若编辑的是工作目录 app，则按下面的命令复验，WORK 设置为首次输出的独立工作目录。

```bash
dotnet build "$WORK/app" --no-restore -c Release
bash v2/eng/with-database.sh postgres dotnet "$WORK/app/bin/Release/net10.0/Meters.dll" "$WORK/recheck.json"
```

## 排错

| 现象 | 检查与处理 |
|---|---|
| 缺包、校验失败或 NU1603 | 检查 FEED、文件名和清单，补齐指定版本及传递包。不要关闭校验 |
| 无法解析 ITenantAccess | 在 AddNexDDD 后登记 AddMultiTenancy&lt;Session&gt;，在租户范围内再解析上下文 |
| 写规则字段未配置为并发令牌 | 在 OnModelCreating 配置 Merchant 的 IsConcurrencyToken，再执行 ConfigureNexDDD(this) |
| 没有权限或看不到记录 | 核对真实用户、租户归属、商户和撤权状态。不要禁用过滤器 |

完成后填写[一页试用表](M10-feedback.md)。不提交凭据、原始异常、业务数据或未脱敏日志。
