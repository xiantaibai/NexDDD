# M1-06 数据库兼容性探测

Linux x64，.NET SDK 10.0.405，EF Core 10.0.16。仅记录实际探测到的能力，后续仓储、并发和消息验证分别取证。

| 数据库 | 驱动及版本 | 还原 | 建连、建表 | 先回滚再提交，重开连接读取 |
|---|---|---|---|---|
| PostgreSQL 17.12 | Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4 | 成功 | 成功 | 通过 |
| SQL Server 2022 Developer | Microsoft.EntityFrameworkCore.SqlServer 10.0.16 | 成功 | 未运行 | 未运行，缺少可用实例或许可确认 |
| MySQL Community 8.4.13 | MySql.EntityFrameworkCore 10.0.12 | 成功 | 成功 | 通过 |
| 人大金仓，目标版本和兼容模式未提供 | 候选 Kingbase.EntityFrameworkCore 10.0.0-alpha.3，传递依赖 Kdbndp_V9 10.0.1.703 | 独立临时项目还原成功 | 未运行 | 未运行，待确认目标环境与受支持驱动 |

在 v2 目录运行下列命令。隔离脚本只在本机动态端口监听，自动创建随机凭据和临时容器，退出时停止容器。SQL Server 分支仅供已在相应环境接受微软条款的使用者显式设置 ACCEPT_EULA=Y 后使用。未选择引擎时，常规测试套件显示跳过，须另外执行数据库套件。

```bash
dotnet restore NexDDD.slnx -m:1
dotnet build NexDDD.slnx -c Release --no-restore
bash eng/with-database.sh postgres
bash eng/with-database.sh mysql
```

DatabaseProbe 在各库执行同一脚本。写入 10.25 后回滚，再开上下文验证无记录。写入 20.37 后提交，再开上下文核对唯一金额。两个实例各运行 1 项，0 失败、0 跳过。

金仓候选包仅在临时 net10.0 工程通过 nuget.org 还原，与 Microsoft.EntityFrameworkCore.Relational 10.0.16 一同解析。该包是预览版本，未加入框架依赖。需要提供目标版本、兼容模式、厂商确认的驱动及独立测试库，再执行同一组建表、事务与并发验证。SQL Server 和金仓待办移交 M2-05。
