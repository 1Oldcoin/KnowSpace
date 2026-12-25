using MyFirstMafAgent.Api.Domain.Auth;
using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>管理员账号表结构（单管理员固定主键 id = 1）。</summary>
[SugarTable("admin_accounts")]
public sealed class AdminAccountSchemaEntity
{
    /// <summary>固定主键，保证只能存在一个管理员账号。</summary>
    [SugarColumn(ColumnName = "id", ColumnDataType = "integer", IsPrimaryKey = true, IsNullable = false)]
    public int Id { get; set; }

    /// <summary>展示昵称。</summary>
    [SugarColumn(ColumnName = "nickname", ColumnDataType = "varchar", Length = 64, IsNullable = false)]
    public string Nickname { get; set; } = string.Empty;

    /// <summary>登录账号（小写）。</summary>
    [SugarColumn(ColumnName = "username", ColumnDataType = "varchar", Length = 64, IsNullable = false)]
    public string Username { get; set; } = string.Empty;

    /// <summary>PBKDF2 口令散列。</summary>
    [SugarColumn(ColumnName = "password_hash", ColumnDataType = "text", IsNullable = false)]
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>创建时间。</summary>
    [SugarColumn(ColumnName = "created_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>最后更新时间。</summary>
    [SugarColumn(ColumnName = "updated_at", ColumnDataType = "timestamptz", IsNullable = false, DefaultValue = "now()")]
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>管理员账号仓储（PostgreSQL）。</summary>
public sealed class SqlSugarAdminAccountRepository(SqlSugarScope database) : IAdminAccountRepository
{
    private const int SingletonId = 1;

    /// <summary>创建管理员账号表（按需）。</summary>
    /// <param name="cancellationToken">取消标记。</param>
    /// <param name="ensureSchema">是否执行结构补建；结构指纹命中时可跳过。</param>
    /// <returns>表示异步操作的任务。</returns>
    public Task InitializeAsync(CancellationToken cancellationToken, bool ensureSchema = true)
    {
        if (ensureSchema) database.CodeFirst.InitTables<AdminAccountSchemaEntity>();
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task<AdminAccount?> GetAsync(CancellationToken cancellationToken)
    {
        var entity = await database.Queryable<AdminAccountSchemaEntity>()
            .Where(account => account.Id == SingletonId)
            .FirstAsync(cancellationToken);
        return entity is null
            ? null
            : new AdminAccount(
                entity.Nickname,
                entity.Username,
                entity.PasswordHash,
                entity.CreatedAt,
                entity.UpdatedAt);
    }

    /// <inheritdoc/>
    public async Task<bool> TryCreateAsync(AdminAccount account, CancellationToken cancellationToken)
    {
        // 显式 SQL + ON CONFLICT DO NOTHING：并发首次注册只有一个请求能插入成功。
        var inserted = await database.Ado.ExecuteCommandAsync(
            """
            INSERT INTO admin_accounts (id, nickname, username, password_hash, created_at, updated_at)
            VALUES (@id, @nickname, @username, @passwordHash, @createdAt, @updatedAt)
            ON CONFLICT (id) DO NOTHING
            """,
            new List<SugarParameter>
            {
                new("@id", SingletonId),
                new("@nickname", account.Nickname),
                new("@username", account.Username),
                new("@passwordHash", account.PasswordHash),
                new("@createdAt", account.CreatedAt),
                new("@updatedAt", account.UpdatedAt)
            });

        return inserted > 0;
    }
}
