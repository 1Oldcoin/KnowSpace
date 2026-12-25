using MyFirstMafAgent.Api.Domain.Auth;
using MyFirstMafAgent.Api.Domain.Avatar;
using MyFirstMafAgent.Api.Domain.Chats;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Domain.Notes;
using MyFirstMafAgent.Api.Domain.Study;
using MyFirstMafAgent.Api.Domain.Todos;
using MyFirstMafAgent.Api.Domain.Topics;
using Microsoft.Extensions.Options;
using MyFirstMafAgent.Api.Application;
using MyFirstMafAgent.Api.Application.Agents;
using MyFirstMafAgent.Api.Application.Health;
using MyFirstMafAgent.Api.Application.Jobs;
using MyFirstMafAgent.Api.Application.Plugins;
using MyFirstMafAgent.Api.Application.Settings;
using MyFirstMafAgent.Api.Application.Todos;
using MyFirstMafAgent.Api.Infrastructure.Persistence;
using MyFirstMafAgent.Api.Infrastructure.Settings;
using MyFirstMafAgent.Api.Options;
using MyFirstMafAgent.Api.Persistence;
using SqlSugar;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>
/// 持久化模块：SqlSugar 客户端与所有仓储实现。
/// 端口（Domain/Application 接口）在这里绑定到 Infrastructure 实现，端点只注入应用服务。
/// </summary>
public static class PersistenceModule
{
    public static IServiceCollection AddSqlSugarPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddSingleton(sp =>
        {
            // 慢查询回调必须挂在每个 SqlSugarClient 上（Scope 会为每个作用域新建上下文），
            // 所以走带 configure 动作的构造函数，而不是只在 Scope 上设一次。
            var diagnostics = sp.GetRequiredService<IOptions<DatabaseDiagnosticsOptions>>().Value;
            var configure = SlowQueryLogger.CreateConfigurator(
                diagnostics, sp.GetRequiredService<ILoggerFactory>());

            var config = new ConnectionConfig
            {
                ConnectionString = connectionString,
                DbType = DbType.PostgreSQL,
                IsAutoCloseConnection = true
            };

            return configure is null
                ? new SqlSugarScope(config)
                : new SqlSugarScope(config, configure);
        });

        // 长寿命后台循环每轮结束时必须归还连接，否则连接池会被慢性占满（见接口注释）。
        services.AddSingleton<IConnectionReleaser, SqlSugarConnectionReleaser>();

        // 健康探针使用**独立的、不进连接池**的连接：直接回答「PostgreSQL 本身活着吗」。
        services.AddSingleton<IDatabaseHealthProbe>(_ => new SqlSugarDatabaseHealthProbe(connectionString));

        // 池探针走共享 SqlSugarScope：回答「应用还能从业务连接池拿到连接吗」。
        // 这两者一起才能区分「数据库挂了」与「我们把池耗尽了」。
        services.AddSingleton<IDatabasePoolProbe, SqlSugarPoolProbe>();

        // 池被耗尽时进程内无法回收（连接握在别的托管对象手里），只能重建进程。
        services.AddHostedService<DatabasePoolWatchdog>();

        // 旧结构（Documents/Chats/Companions）仍使用这两个聚合根存储。
        services.AddSingleton<KnowledgeBaseStore>();
        services.AddSingleton<IDocumentIndexSource>(sp => sp.GetRequiredService<KnowledgeBaseStore>());
        services.AddSingleton<IKnowledgeBaseMaintenanceStore>(sp => sp.GetRequiredService<KnowledgeBaseStore>());
        services.AddSingleton<KnowledgeChatStore>();
        services.AddSingleton<CompanionStore>();

        // 向量规格、索引生命周期、事务性 Outbox 与摘要缓存。
        services.AddSingleton<SqlSugarEmbeddingSpecStore>();
        services.AddSingleton<IEmbeddingSpecStore>(sp => sp.GetRequiredService<SqlSugarEmbeddingSpecStore>());
        services.AddSingleton<IModelBindingStore>(sp => sp.GetRequiredService<SqlSugarEmbeddingSpecStore>());
        services.AddSingleton<SqlSugarIndexStore>();
        services.AddSingleton<IKnowledgeIndexStore>(sp => sp.GetRequiredService<SqlSugarIndexStore>());
        services.AddSingleton<IIndexVectorStore>(sp => sp.GetRequiredService<SqlSugarIndexStore>());
        services.AddSingleton<IOutboxStore>(sp => sp.GetRequiredService<SqlSugarIndexStore>());
        services.AddSingleton<SqlSugarSummaryStore>();
        services.AddSingleton<ISummaryStore>(sp => sp.GetRequiredService<SqlSugarSummaryStore>());

        // DDD 分层：领域仓储端口 → 基础设施实现。
        services.AddSingleton<SqlSugarNoteRepository>();
        services.AddSingleton<INoteRepository>(sp => sp.GetRequiredService<SqlSugarNoteRepository>());
        // 活跃度报告是纯读的跨表统计，单独一个 store，不塞进 KnowledgeBaseStore（后者负责资料状态机）。
        services.AddSingleton<SqlSugarActivityStore>();
        services.AddSingleton<IActivityQuery>(sp => sp.GetRequiredService<SqlSugarActivityStore>());
        // 知识图谱同样是纯读的跨表查询（含每份资料的向量重心）。
        services.AddSingleton<SqlSugarKnowledgeGraphStore>();
        services.AddSingleton<IKnowledgeGraphQuery>(sp => sp.GetRequiredService<SqlSugarKnowledgeGraphStore>());
        // 学习画像快照：按「知识库 + 本地日期」唯一，一天一份。
        services.AddSingleton<SqlSugarLearningProfileStore>();
        services.AddSingleton<ILearningProfileStore>(sp => sp.GetRequiredService<SqlSugarLearningProfileStore>());
        // 概念实体（N5）：实体表 + 提及表 + 抽取状态表，都只有这一个实现。
        services.AddSingleton<SqlSugarEntityStore>();
        services.AddSingleton<IEntityRepository>(sp => sp.GetRequiredService<SqlSugarEntityStore>());
        services.AddSingleton<SqlSugarTopicRepository>();
        services.AddSingleton<ITopicRepository>(sp => sp.GetRequiredService<SqlSugarTopicRepository>());
        services.AddSingleton<SqlSugarStudyRepository>();
        services.AddSingleton<IStudyRepository>(sp => sp.GetRequiredService<SqlSugarStudyRepository>());
        // 网页管理员账号（单账号）：首次用访问密钥初始化后，登录改走账号密码。
        services.AddSingleton<SqlSugarAdminAccountRepository>();
        services.AddSingleton<IAdminAccountRepository>(sp => sp.GetRequiredService<SqlSugarAdminAccountRepository>());
        services.AddSingleton<SqlSugarAvatarRepository>();
        services.AddSingleton<IAvatarRepository>(sp => sp.GetRequiredService<SqlSugarAvatarRepository>());

        // 聊天历史回读（MCP chat:read）：四张历史表合成一个只读视图。
        services.AddSingleton<IChatHistoryStore, SqlSugarChatHistoryStore>();

        services.AddSingleton<SqlSugarSettingsRepository>();
        services.AddSingleton<ISettingsRepository>(sp => sp.GetRequiredService<SqlSugarSettingsRepository>());
        services.AddSingleton<SqlSugarKnowledgeSearchRepository>();
        services.AddSingleton<IDocumentSearchRepository>(sp => sp.GetRequiredService<SqlSugarKnowledgeSearchRepository>());
        services.AddSingleton<SqlSugarLexicalSearchRepository>();
        services.AddSingleton<ILexicalSearchRepository>(sp => sp.GetRequiredService<SqlSugarLexicalSearchRepository>());
        services.AddSingleton<SqlSugarDocumentTextRepository>();
        services.AddSingleton<IDocumentTextRepository>(sp => sp.GetRequiredService<SqlSugarDocumentTextRepository>());
        services.AddSingleton<IKnowledgeBaseDirectory, SqlSugarKnowledgeBaseDirectory>();
        services.AddSingleton<KnowledgePackageStore>();
        services.AddSingleton<IKnowledgePackageStore>(sp => sp.GetRequiredService<KnowledgePackageStore>());

        // 插件安装态（启用/配置/授权/范围）与调用审计。
        services.AddSingleton<SqlSugarPluginRegistry>();
        services.AddSingleton<IPluginRegistry>(sp => sp.GetRequiredService<SqlSugarPluginRegistry>());
        services.AddSingleton<IPluginItemMap>(sp => sp.GetRequiredService<SqlSugarPluginRegistry>());
        services.AddSingleton<IPluginSyncStateStore>(sp => sp.GetRequiredService<SqlSugarPluginRegistry>());

        // 外部智能体客户端（MCP 接入方）与调用审计。
        services.AddSingleton<SqlSugarAgentClientStore>();
        services.AddSingleton<IAgentClientStore>(sp => sp.GetRequiredService<SqlSugarAgentClientStore>());
        services.AddSingleton<IAgentCallLogStore>(sp => sp.GetRequiredService<SqlSugarAgentClientStore>());

        // OAuth 授权服务器状态（客户端、同意、授权码、刷新令牌、认证事件）。
        services.AddSingleton<SqlSugarOAuthStore>();
        services.AddSingleton<MyFirstMafAgent.Api.OAuth.IOAuthStore>(sp => sp.GetRequiredService<SqlSugarOAuthStore>());

        // 长任务队列（落库 + 租约，重启不丢任务）。
        services.AddSingleton<SqlSugarJobQueue>();
        services.AddSingleton<IJobQueue>(sp => sp.GetRequiredService<SqlSugarJobQueue>());

        // 待办：全局表，与知识库无关。仓储 + 应用服务都是无状态单例。
        services.AddSingleton<SqlSugarTodoRepository>();
        services.AddSingleton<ITodoRepository>(sp => sp.GetRequiredService<SqlSugarTodoRepository>());
        services.AddSingleton<TodoService>();

        // AI 建待办：解析（只读，永不写库）与批量落库（幂等）分开注册。
        // 批量服务显式传入变更信号：少了它，AI 建出来的待办要等下一轮轮询才会提醒。
        services.AddSingleton<TodoParseService>();

        // 学习计划（N4）：也走「只出草稿」的路子，但依赖 scoped 的学习画像服务，
        // 所以这里必须是 scoped——把它注册成单例会在容器校验时报「单例不能消费 scoped」。
        services.AddScoped<TodoPlanService>();
        services.AddSingleton(sp => new TodoBatchService(
            sp.GetRequiredService<ITodoRepository>(),
            signal: sp.GetRequiredService<TodoReminderSignal>()));

        // 提醒链路：变更信号（写操作后叫醒调度器）→ 广播器（推给壳层）→ 推进器（CAS + 投递）。
        // 三者都必须单例：各自持有跨请求的状态（信号量、订阅表），new 一份就等于没有。
        services.AddSingleton<TodoReminderSignal>();
        services.AddSingleton<TodoReminderStream>();
        services.AddSingleton<TodoReminderProcessor>();

        return services;
    }
}
