using SqlSugar;

namespace MyFirstMafAgent.Api.Infrastructure.Persistence;

/// <summary>
/// 事务收口：把「开事务 / 提交 / 异常回滚」压成一个方法，避免每个 Store 手写一遍。
///
/// <para>
/// 手写版本的真实故障是<b>半开事务</b>：某条分支提前 <c>return</c> 却没 Commit 也没 Rollback，
/// 连接被事务占住直到请求结束，连接池几轮就被打满（见 <c>ConnectionReleaseMiddleware</c> 的注释）。
/// 统一入口后，提交只发生在委托正常返回之后，其余路径一律回滚。
/// </para>
/// </summary>
public static class DatabaseTransaction
{
    /// <summary>
    /// 在一个事务里执行 <paramref name="body"/> 并返回其结果。
    /// 委托抛出任何异常都会先回滚再把原始异常抛出（含取消）。
    /// </summary>
    /// <typeparam name="T">委托的返回类型。</typeparam>
    /// <param name="database">要开启事务的数据库作用域。</param>
    /// <param name="body">事务内要执行的操作；内部不要自己再开事务。</param>
    /// <returns>委托的返回值。</returns>
    /// <exception cref="AggregateException">回滚本身失败时抛出，内层同时携带原始异常与回滚异常。</exception>
    public static async Task<T> UseTransactionAsync<T>(this SqlSugarScope database, Func<Task<T>> body)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(body);

        await database.Ado.BeginTranAsync().ConfigureAwait(false);
        T result;
        try
        {
            result = await body().ConfigureAwait(false);
        }
        catch (Exception original)
        {
            await RollbackAsync(database, original).ConfigureAwait(false);
            throw;
        }

        // 提交失败同样要回滚，否则事务留在连接上。
        try
        {
            await database.Ado.CommitTranAsync().ConfigureAwait(false);
        }
        catch (Exception commitFailure)
        {
            await RollbackAsync(database, commitFailure).ConfigureAwait(false);
            throw;
        }

        return result;
    }

    /// <summary>
    /// 无返回值版本，语义与 <see cref="UseTransactionAsync{T}"/> 一致。
    /// </summary>
    /// <param name="database">要开启事务的数据库作用域。</param>
    /// <param name="body">事务内要执行的操作；内部不要自己再开事务。</param>
    /// <returns>表示异步操作的任务。</returns>
    public static Task UseTransactionAsync(this SqlSugarScope database, Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return database.UseTransactionAsync(async () =>
        {
            await body().ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>
    /// 回滚并保留原始异常：回滚失败时不吞掉原始异常，而是把两个异常一起交给调用方。
    /// </summary>
    /// <param name="database">要回滚的数据库作用域。</param>
    /// <param name="original">触发回滚的原始异常。</param>
    /// <returns>表示异步操作的任务。</returns>
    private static async Task RollbackAsync(SqlSugarScope database, Exception original)
    {
        try
        {
            await database.Ado.RollbackTranAsync().ConfigureAwait(false);
        }
        catch (Exception rollbackFailure)
        {
            // 连接已断时回滚必然失败；保留两边信息，避免只看到"回滚失败"而不知道真正原因。
            throw new AggregateException("数据库事务回滚失败。", original, rollbackFailure);
        }
    }
}
