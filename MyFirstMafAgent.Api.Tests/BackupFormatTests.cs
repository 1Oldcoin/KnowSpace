using System.Text.Json;
using MyFirstMafAgent.Api.Application.Backup;
using MyFirstMafAgent.Api.Infrastructure.Backup;

namespace MyFirstMafAgent.Api.Tests;

/// <summary>
/// 备份包的两条硬约束：
/// <list type="number">
///   <item>清单必须能被读回来（字段名与格式版本是跨版本兼容的唯一依据）；</item>
///   <item>解压路径不得逃出目标目录（zip entry 名<strong>不是</strong>可信输入）。</item>
/// </list>
/// </summary>
public sealed class BackupFormatTests
{
    [Fact]
    public void Manifest_round_trips_through_the_package_json_options()
    {
        var manifest = new BackupManifest
        {
            AppVersion = "1.0.5",
            PostgreSqlMajorVersion = 17,
            CreatedAt = DateTimeOffset.Parse("2026-11-13T08:00:00Z"),
            DatabaseDumpSha256 = "abc123",
            DatabaseDumpBytes = 1024,
            UploadFileCount = 3,
            UploadBytes = 2048
        };

        var json = JsonSerializer.Serialize(manifest, BackupFormat.JsonOptions);
        var restored = JsonSerializer.Deserialize<BackupManifest>(json, BackupFormat.JsonOptions);

        Assert.NotNull(restored);
        Assert.Equal(BackupFormat.FormatId, restored.Format);
        Assert.Equal(manifest.AppVersion, restored.AppVersion);
        Assert.Equal(manifest.PostgreSqlMajorVersion, restored.PostgreSqlMajorVersion);
        Assert.Equal(manifest.CreatedAt, restored.CreatedAt);
        Assert.Equal(manifest.DatabaseDumpSha256, restored.DatabaseDumpSha256);
        Assert.Equal(manifest.UploadFileCount, restored.UploadFileCount);
    }

    [Fact]
    public void Manifest_defaults_to_the_current_format_id()
    {
        // 默认值就是格式标识：写入方忘了赋值也不会产出「无格式」的包。
        Assert.Equal(BackupFormat.FormatId, new BackupManifest().Format);
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("uploads/2f1c/detail.pdf")]
    [InlineData("uploads\\2f1c\\detail.pdf")]
    public void NormalizeEntryPath_accepts_relative_paths(string entryName)
    {
        var normalized = BackupPathSafety.NormalizeEntryPath(entryName);

        Assert.NotNull(normalized);
        Assert.DoesNotContain("..", normalized, StringComparison.Ordinal);
        Assert.False(Path.IsPathRooted(normalized));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("uploads/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/system32/evil.dll")]
    [InlineData("./manifest.json")]
    public void NormalizeEntryPath_rejects_entries_that_escape_the_target(string entryName)
    {
        Assert.Null(BackupPathSafety.NormalizeEntryPath(entryName));
    }

    [Fact]
    public void IsUnder_detects_escapes_after_path_normalization()
    {
        var root = Path.Combine(Path.GetTempPath(), "zhijian-backup-root");

        Assert.True(BackupPathSafety.IsUnder(Path.Combine(root, "uploads", "a.pdf"), root));
        Assert.False(BackupPathSafety.IsUnder(Path.Combine(root, "..", "outside.pdf"), root));
    }
}
