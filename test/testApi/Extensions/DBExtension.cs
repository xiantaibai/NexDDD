using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShardingCore;
using ShardingCore.Core.DbContextCreator;
using ShardingCore.TableExists.Abstractions;
using NexDDD.Core.App;
using NexDDD.Provider.EntityFrameworkCore.Extensions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using testApi.EntityTableRoutes;
using testApi.MultiTenantDbContext;
using DotNetCore.CAP;
using NexDDD.Core.Integration;
using testApi.Events;
using NexDDD.Provider.Cap;

namespace testApi.Extensions
{
    /// <summary>
    /// 提供示例与回归验证模块的注册与扩展入口，集中封装基础设施接入和通用辅助操作。
    /// </summary>
    public static class DBExtension
    {
        /// <summary>
        /// 添加 测试 上下文1
        /// </summary>
        /// <param name="services">宿主服务集合。</param>
        /// <param name="constr">由宿主配置提供的测试库连接串。</param>
        public static void AddDBContext(this IServiceCollection services, string constr)
        {
            services.AddShardingDbContext<TestDbContext>()
                .UseRouteConfig(op =>
                {
                    op.AddShardingTableRoute<BlogTableRoute2>();
                })
                .UseConfig(op =>
                {
                    op.ThrowIfQueryRouteNotMatch = false;
                    op.UseShardingQuery((conn, builder) =>
                    {
                        builder.UseMySql(conn, ServerVersion.AutoDetect(conn), builder =>
                        {
                            builder.UseRelationalNulls();
                        });

                        builder.LogTo(Console.WriteLine, LogLevel.Information)
                                .EnableSensitiveDataLogging()
                                .EnableDetailedErrors();
                    });

                    op.UseShardingTransaction((connection, builder) =>
                    {
                        builder.UseMySql(connection, new MySqlServerVersion(new Version()));

                        builder.LogTo(Console.WriteLine, LogLevel.Information)
                                .EnableSensitiveDataLogging()
                                .EnableDetailedErrors();
                    });

                    op.AddDefaultDataSource("ds0", constr);
                })
                 .ReplaceService<ITableEnsureManager, CusMySqlTableEnsureManager>()
                 .ReplaceService<IDbContextCreator, CustomerDbContextCreator>(ServiceLifetime.Singleton)
                .AddShardingCore();
            // 替换
            services.Replace(
                            ServiceDescriptor.Singleton<IDbContextCreator, CustomerDbContextCreator>());

            // 事务
            services.AddUnitOfWork<TestDbContext>();
        }


        /// <summary>
        /// 添加 运营商 上下文
        /// </summary>
        /// <param name="services"></param>
        public static void AddDBContext2(this IServiceCollection services)
        {
            
        }

        public static void AddIntegrationEvent(this IServiceCollection services, string constr, string brokers)
        {
            // 注册 CAP 集成事件。
            services.AddIntegrationEventServices(typeof(CreateBlogDomainIntegrationEvent))
                .UseCap();

            services.AddCap(x =>
            {
                x.UseMySql(opt =>
                {
                    opt.ConnectionString = constr;
                    opt.TableNamePrefix = "inventory";
                });
                x.UseKafka(kafkaOption =>
                {
                    kafkaOption.Servers = brokers;

                    // ⭐ 发布确认
                    kafkaOption.MainConfig.Add("acks", "all");

                    // ⭐ 自动创建 Topic
                    kafkaOption.MainConfig.Add("allow.auto.create.topics", "true");

                    kafkaOption.CustomHeadersBuilder = (kafkaResult, sp) => new List<KeyValuePair<string, string>>
                    {
                        new KeyValuePair<string, string>("my.kafka.offset", kafkaResult.Offset.ToString()),
                        new KeyValuePair<string, string>("my.kafka.partition", kafkaResult.Partition.ToString())
                    };
                });

                x.UseDashboard();

                x.TopicNamePrefix = "CapTest";
                x.DefaultGroupName = "testapi-service";
            });
        }
    }
}