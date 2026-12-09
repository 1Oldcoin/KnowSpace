using MyFirstMafAgent.Api.Application.Knowledge;
using MyFirstMafAgent.Api.Application.KnowledgePackages;
using MyFirstMafAgent.Api.Documents;
using MyFirstMafAgent.Api.Domain.Knowledge;
using MyFirstMafAgent.Api.Infrastructure.Embedding;
using MyFirstMafAgent.Api.Models;

namespace MyFirstMafAgent.Api.Hosting;

/// <summary>
/// 知识模块：向量规格、索引生命周期、检索路由、摘要、摄取与检索应用服务。
/// 统一知识数据面——REST、MCP 和未来插件都复用这里的应用服务。
/// </summary>
public static class KnowledgeModule
{
    public static IServiceCollection AddKnowledgeModule(this IServiceCollection services)
    {
        services.AddSingleton<IEmbeddingGeneratorProvider, EmbeddingModelRegistry>();
        services.AddSingleton<EmbeddingSpecService>();
        // 重排是无状态纯计算；换神经重排只需替换这一行注册。
        services.AddSingleton<IChunkReranker, CoverageReranker>();
        services.AddSingleton<RetrievalRouter>();
        services.AddSingleton<IndexLifecycleManager>();
        services.AddScoped<ISummaryModelClient, SummaryModelClient>();

        services.AddScoped<KnowledgeIngestionService>();
        services.AddScoped<SummaryService>();
        services.AddScoped<KnowledgeSearchService>();
        services.AddScoped<DocumentContentService>();
        // 活跃度报告：只读统计，不调模型；是后续「学习画像 / 学习计划」的数据地基。
        services.AddScoped<KnowledgeActivityService>();
        // 知识图谱（L1）：只读，不调模型，也不参与检索。
        services.AddScoped<KnowledgeGraphService>();
        // 学习画像：把活跃度报告提炼成可给学习计划使用的事实；重建任务与手动刷新共用。
        services.AddScoped<LearningProfileService>();
        // 概念实体（N5）：抽取是慢操作，走任务；纠错是即时操作，直接调仓储。
        services.AddScoped<EntityExtractionService>();
        services.AddScoped<EntityService>();
        // 知识库删除：数据库、磁盘两侧都要清理，因此单独成一个应用服务而不是塞进端点。
        services.AddScoped<KnowledgeBaseDeletionService>();

        // 知识库包：导出是纯读，导入会写文件与数据库，按请求生命周期注册。
        services.AddScoped<KnowledgePackageExporter>();
        services.AddScoped<KnowledgePackageImporter>();

        return services;
    }
}
