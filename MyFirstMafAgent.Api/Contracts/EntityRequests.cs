namespace MyFirstMafAgent.Api.Contracts;

/// <summary>实体改名请求。</summary>
/// <param name="Name">新名字。</param>
public sealed record RenameEntityRequest(string? Name);

/// <summary>实体加别名请求。</summary>
/// <param name="Aliases">别名列表。</param>
public sealed record AddEntityAliasesRequest(IReadOnlyList<string>? Aliases);

/// <summary>实体合并请求。</summary>
/// <param name="SourceId">要被合并掉的实体 ID（合进路由里的那个）。</param>
public sealed record MergeEntityRequest(Guid? SourceId);

/// <summary>实体屏蔽开关请求。</summary>
/// <param name="Blocked">true 表示屏蔽，false 表示取消屏蔽。</param>
public sealed record SetEntityBlockedRequest(bool Blocked);
