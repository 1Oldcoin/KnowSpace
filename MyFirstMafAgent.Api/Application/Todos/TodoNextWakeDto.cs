namespace MyFirstMafAgent.Api.Application.Todos;

/// <summary>
/// 「下一次该在什么时候醒来」的摘要，供桌面壳注册 Windows 计划任务。
///
/// <para>
/// 只回答两个问题：还有没有待提醒、下一条在什么时候。
/// 刻意<b>不</b>返回完整待办列表：壳层不需要，返回它只会诱使壳层去解析业务字段。
/// </para>
/// </summary>
/// <param name="NextAt">下一次提醒的瞬时（UTC）；null 表示没有已排定的提醒，壳层应删除计划任务。</param>
/// <param name="Count">已排定的提醒条数（上限 500，超出部分不影响 <paramref name="NextAt"/> 的正确性）。</param>
public sealed record TodoNextWakeDto(DateTimeOffset? NextAt, int Count);
