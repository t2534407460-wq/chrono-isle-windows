using System.Text;
using ChronoIsle.App.Services.Knowledge;

namespace ChronoIsle.Knowledge.Tests;

public sealed class ObsidianKnowledgeTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "chronoisle-knowledge-tests", Guid.NewGuid().ToString("N"));
    readonly ObsidianKnowledgeIndex index = new();
    readonly string vault;

    public ObsidianKnowledgeTests()
    {
        vault = Path.Combine(directory, "本地知识库");
        Directory.CreateDirectory(vault);
    }

    [Fact]
    public async Task Chinese_and_code_queries_return_original_lines_metadata_and_heading()
    {
        Write("项目/备份.md", "---\nstatus: 已修改待测试\n---\n# 备份恢复\n恢复数据库前需要停止应用。\n调用 RestoreDatabaseAsync 执行恢复。\n");
        Write("其他.md", "# 天气\n今天有阵雨。\n");
        var chinese = await index.SearchAsync(vault, "数据库如何恢复");
        var source = Assert.Single(chinese.Sources);
        Assert.Equal(4, source.StartLine);
        Assert.Equal("备份恢复", source.Heading);
        Assert.Contains("已修改待测试", source.Metadata);
        Assert.Contains("恢复数据库前需要停止应用。", source.Text);
        Assert.True(source.EndLine >= 6);
        var code = await index.SearchAsync(vault, "RestoreDatabaseAsync");
        Assert.Equal(source.RelativePath, Assert.Single(code.Sources).RelativePath);
    }

    [Fact]
    public async Task Refresh_updates_additions_edits_deletions_and_renames_without_restart()
    {
        var path = Write("备份.md", "恢复数据库前需要停止应用。");
        Assert.Contains("停止应用", Assert.Single((await index.SearchAsync(vault, "数据库恢复")).Sources).Text);
        File.WriteAllText(path, "恢复数据库现在需要先导出备份。", Encoding.UTF8);
        Assert.Contains("先导出备份", Assert.Single((await index.SearchAsync(vault, "数据库恢复")).Sources).Text);
        File.Move(path, Path.Combine(vault, "恢复流程.md"));
        Assert.Equal("恢复流程.md", Assert.Single((await index.SearchAsync(vault, "数据库恢复")).Sources).RelativePath);
        File.Delete(Path.Combine(vault, "恢复流程.md"));
        Assert.Empty((await index.SearchAsync(vault, "数据库恢复")).Sources);
    }

    [Fact]
    public async Task Unreadable_or_oversized_notes_are_removed_from_cached_results()
    {
        var path = Write("备份.md", "恢复数据库前需要停止应用。");
        await index.SearchAsync(vault, "数据库恢复");
        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // A changed timestamp forces a re-read of the cache entry.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
            var unavailable = await index.SearchAsync(vault, "数据库恢复");
            Assert.Empty(unavailable.Sources);
            Assert.Equal(1, unavailable.SkippedCount);
        }
        File.WriteAllText(path, new string('x', 2 * 1024 * 1024 + 1));
        var oversized = await index.SearchAsync(vault, "数据库恢复");
        Assert.Empty(oversized.Sources);
        Assert.Equal(1, oversized.SkippedCount);
    }

    [Fact]
    public async Task Hidden_metadata_trash_attachments_and_invalid_utf8_are_not_sent()
    {
        Write(".obsidian/config.md", "数据库恢复 SECRET_CONFIG");
        Write(".trash/old.md", "数据库恢复 SECRET_TRASH");
        Write(".claudian/history.md", "数据库恢复 SECRET_HISTORY");
        Write("attachment.pdf", "数据库恢复 SECRET_PDF");
        File.WriteAllBytes(Path.Combine(vault, "invalid.md"), [0xff, 0xff, 0x61]);
        Write("正文.md", "恢复数据库前需要停止应用。");
        var result = await index.SearchAsync(vault, "数据库恢复");
        Assert.Equal(1, result.NoteCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.DoesNotContain("SECRET", Assert.Single(result.Sources).Text);
    }

    [Fact]
    public async Task Switching_scope_cannot_reuse_previous_vault_notes()
    {
        Write("备份.md", "恢复数据库前需要停止应用。");
        var subdirectory = Path.Combine(vault, "空目录");
        Directory.CreateDirectory(subdirectory);
        Assert.NotEmpty((await index.SearchAsync(vault, "数据库恢复")).Sources);
        Assert.Empty((await index.SearchAsync(subdirectory, "数据库恢复")).Sources);
    }

    [Fact]
    public async Task Long_lines_are_bounded_and_sources_are_diversified()
    {
        for (var i = 0; i < 8; i++) Write($"备份{i}.md", string.Concat(Enumerable.Repeat("数据库恢复要停止应用。", 800)));
        var result = await index.SearchAsync(vault, "数据库恢复");
        Assert.Equal(6, result.Sources.Count);
        Assert.All(result.Sources, s => Assert.True(s.Text.Length <= 1800));
        Assert.All(result.Sources.GroupBy(s => s.RelativePath), g => Assert.True(g.Count() <= 2));
    }

    [Fact]
    public async Task Very_long_headings_do_not_multiply_unbounded_metadata_per_chunk()
    {
        Write("备份.md", "# 数据库恢复" + new string('a', 200000) + "\n恢复数据库前需要停止应用。");
        var result = await index.SearchAsync(vault, "数据库恢复");
        Assert.NotEmpty(result.Sources);
        Assert.All(result.Sources, source => Assert.True(source.Heading.Length <= 200));
    }

    [Fact]
    public async Task Concurrent_queries_and_cancellation_leave_the_index_usable()
    {
        Write("备份.md", "恢复数据库前需要停止应用。");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => index.SearchAsync(vault, "数据库恢复", cancellation.Token));
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => index.SearchAsync(vault, "数据库恢复")));
        Assert.All(results, r => Assert.Single(r.Sources));
    }

    [Fact]
    public async Task Source_freshness_check_rejects_a_deleted_file()
    {
        var path = Write("备份.md", "恢复数据库前需要停止应用。");
        var result = await index.SearchAsync(vault, "数据库恢复");
        File.Delete(path);
        Assert.False(await index.SourcesUnchangedAsync(result));
    }

    string Write(string relative, string text)
    {
        var path = Path.Combine(vault, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    public void Dispose()
    {
        // Only this fixture's generated temporary directory is removed.
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
    }
}
