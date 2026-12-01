using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using ChronoIsle.App;
using ChronoIsle.App.Services;
using ChronoIsle.App.Services.Sync;

namespace ChronoIsle.Tests;

public sealed class SmesWorkItemTests
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("70", 8, "BP定版")]
    [InlineData("71", 8, "BP定版")]
    [InlineData("7.0", 8, "页面设计定版")]
    [InlineData("7.1", 8, "页面设计定版")]
    [InlineData("6.1", 12, "添加H5MenuSetting")]
    [InlineData("6.2", 12, "添加H5MenuSetting")]
    [InlineData("6.0", 13, "API代码推送")]
    [InlineData("6.0.0", 13, "API代码推送")]
    [InlineData("6.0.10", 13, "API代码推送")]
    [InlineData("3.2", 6, "群组权限")]
    [InlineData("3.2.2", 6, "群组权限")]
    [InlineData("3.3.1", 6, "群组权限")]
    [InlineData("3.4", 6, "群组权限")]
    [InlineData("3.4.1", 6, "群组权限")]
    public void VersionUsesTheConfiguredChecklist(string version, int count, string check)
    {
        Assert.Equal(count, SmesWorkItem.Template(version).Count);
        Assert.Contains(check, SmesWorkItem.Template(version));
        Assert.Equal("测试报告", SmesWorkItem.Template(version)[^1]);
        Assert.Empty(SmesWorkItem.Template("5.0"));
        Assert.Empty(SmesWorkItem.Template(""));
    }

    [Fact]
    public void ReminderFollowsBeijingDateAndStopsAgingAfterReporting()
    {
        var due = new DateOnly(2026, 11, 19);
        var item = new SmesWorkItem(new SmesSourceRecord("r1", "执行人", "验收单", null, null, null, "7.0",
            due, "进行中", null, null, null, null), []);
        var midnight = new DateTimeOffset(2026, 11, 19, 16, 0, 0, TimeSpan.Zero);
        Assert.Equal(IslandIndicatorState.PendingTodo, item.GetReminderIndicator(midnight.AddMinutes(-61)));
        Assert.Equal(IslandIndicatorState.DueSoonTodo, item.GetReminderIndicator(midnight.AddHours(-1)));
        Assert.Equal(IslandIndicatorState.OverdueTodo, item.GetReminderIndicator(midnight));
        Assert.Equal(IslandIndicatorState.PendingTodo, (item with { Source = item.Source with { DueDate = null } }).GetReminderIndicator(midnight));
        var tested = (item with { OverdueSince = due.AddDays(1) }).Refresh(item.Source with { UpdateProgress = ["测试区"] }, due.AddDays(1));
        Assert.True(tested.NeedsReport);
        Assert.Equal(IslandIndicatorState.PendingTodo, tested.GetReminderIndicator(midnight));
        Assert.Null(tested.ActiveOverdueSince);
        Assert.Null(item.Refresh(tested.Source, due.AddDays(1)).OverdueSince);

        var late = item.Refresh(item.Source, due.AddDays(1));
        var extended = late.Refresh(late.Source with { DueDate = due.AddDays(4) }, due.AddDays(2));
        Assert.Null(extended.ActiveOverdueSince);
        Assert.Equal(due.AddDays(1), extended.OverdueSince);
        Assert.Equal(IslandIndicatorState.PendingTodo, extended.GetReminderIndicator(midnight.AddDays(1)));
        Assert.Equal(due.AddDays(5), extended.Refresh(extended.Source, due.AddDays(5)).ActiveOverdueSince);
        Assert.Equal(due, extended.Refresh(extended.Source with { DueDate = due.AddDays(-1) }, due).ActiveOverdueSince);
        Assert.Null(extended.Refresh(extended.Source with { DueDate = null }, due.AddDays(5)).ActiveOverdueSince);

        var reported = item with { Report = new SmesReport(Guid.NewGuid(), item.Source.Id, item.Source.Assignee, "7.0",
            due, "", null, null, null) };
        Assert.Equal(IslandIndicatorState.Idle, reported.GetReminderIndicator(midnight));
        var official = reported with { ReportWritten = true, Source = item.Source with { OfficialUpdate = "是" } };
        Assert.Equal(IslandIndicatorState.Idle, official.GetReminderIndicator(midnight));
    }

    [Fact]
    public async Task SourceRoutingOverdueReportAndConfirmationSurviveRepeatedSnapshots()
    {
        const string email = "tester@example.test";
        const string assignee = "测试执行人";
        var root = Directory.CreateTempSubdirectory("chrono-smes-test-");
        var fullPath = Path.GetFullPath(root.FullName);
        try
        {
            using var handler = new AccountHandler();
            using var account = new CloudAccountClient(Path.Combine(fullPath, "account"), handler);
            await account.LoginAsync(email, "test-only-password");
            var now = new DateTimeOffset(2026, 11, 18, 17, 0, 0, TimeSpan.Zero);
            var today = new DateOnly(2026, 11, 19);
            var store = new SmesWorkItemStore(account, new LifeDataService(Path.Combine(fullPath, "test.db")), fullPath, () => now);
            Write("connection.json", new SmesConnection(email, assignee));

            var first = new SmesSourceRecord("r1", assignee, "合成单 A", null, "验收客户", "test-a", "70", today.AddDays(-1), "待开始", null, null, null, null);
            var second = first with { Id = "r2", Title = "合成单 B", Version = "6.0.10", DueDate = today, Progress = "进行中" };
            var foreign = first with { Id = "r3", Assignee = "另一个人" };
            var stopped = first with { Id = "r4", Progress = "已停滞" };
            Snapshot(now, first, second, foreign, stopped);
            var items = store.Refresh().Items;
            Assert.Equal(new[] { "r1", "r2" }, items.Select(item => item.Source.Id));
            Assert.Equal(today, items[0].OverdueSince);
            Assert.Null(items[1].OverdueSince);

            var checks = items[0].Checks.ToArray();
            Assert.All(checks[..^1], check => Assert.Equal(SmesCheckStatus.NotApplicable, check.Status));
            Assert.Equal(SmesCheckStatus.Pending, checks[^1].Status);

            checks[0] = checks[0] with { Status = SmesCheckStatus.LegacyPending, Detail = "BP/交付" };
            checks[1] = checks[1] with { Status = SmesCheckStatus.LegacyPending };
            checks[^1] = checks[^1] with { Status = SmesCheckStatus.NotApplicable };
            store.SaveChecks(first.Id, checks);
            checks = store.Refresh().Items[0].Checks.ToArray();
            Assert.Equal(new SmesCheck("BP定版", SmesCheckStatus.Pending, "BP/交付"), checks[0]);
            Assert.Equal(SmesCheckStatus.NotApplicable, checks[1].Status);
            Assert.Equal(SmesCheckStatus.Pending, checks[^1].Status);

            checks[0] = checks[0] with { Status = SmesCheckStatus.Confirmed };
            checks[2] = checks[2] with { Detail = "旧草稿说明" };
            checks[^1] = checks[^1] with { Status = SmesCheckStatus.NotApplicable, Detail = " " };
            checks[1] = checks[1] with { Status = SmesCheckStatus.Pending };
            var incomplete = Assert.Throws<InvalidOperationException>(() => store.ConfirmReport(first.Id, checks));
            Assert.Equal("请填写测试报告文件名、路径或链接。请完成核对（页面设计定版、测试报告）。", incomplete.Message);
            Assert.Null(store.Refresh().Items[0].Report);
            checks[^1] = checks[^1] with { Status = SmesCheckStatus.Confirmed };
            Assert.StartsWith("请填写测试报告", Assert.Throws<InvalidOperationException>(() => store.ConfirmReport(first.Id, checks)).Message);
            checks[^1] = checks[^1] with { Detail = "验收报告.docx" };
            Assert.Equal("请完成核对（页面设计定版）。", Assert.Throws<InvalidOperationException>(() => store.ConfirmReport(first.Id, checks)).Message);
            store.SaveChecks(first.Id, checks);
            Assert.Equal(SmesCheckStatus.Pending, store.Refresh().Items[0].Checks[1].Status);
            checks[1] = checks[1] with { Status = SmesCheckStatus.NotApplicable };
            store.SaveChecks(first.Id, checks);
            Assert.Equal(checks, store.Refresh().Items[0].Checks);
            store.ConfirmReport(first.Id, checks);
            var pending = store.Refresh().Items[0];
            Assert.Equal("报工待回写", pending.Status);
            Assert.Equal(second.Id, Assert.Single(store.ReadPendingReminders()).Source.Id);
            Assert.Equal(today, pending.Report!.ActualFinishDate);
            Assert.Equal("BP定版：BP/交付\n测试报告：验收报告.docx", pending.Report.UpdateDirectory);
            Assert.Equal(new[] { "88", "测试区" }, pending.UpdateHistory.Select(update => update.Area));
            Assert.All(pending.UpdateHistory, update => Assert.False(update.Confirmed));
            Assert.Throws<InvalidOperationException>(() => store.ConfirmReport(first.Id, checks));
            Assert.Equal(pending.Report.OperationId, store.Refresh().Items[0].Report!.OperationId);

            var partial = first with { Version = "7.0", Progress = "已完成", ProgressPercent = 100, ActualFinishDate = today, UpdateProgress = ["正式区"] };
            Snapshot(now.AddMinutes(1), partial, second);
            Assert.Equal("报工待回写", store.Refresh().Items[0].Status);
            using (var outbox = JsonDocument.Parse(File.ReadAllText(Path.Combine(fullPath, "outbox.json"))))
                Assert.Single(outbox.RootElement.GetProperty("reports").EnumerateArray());
            var written = partial with { UpdateDirectory = pending.Report.UpdateDirectory, UpdateProgress = ["测试区"] };
            Snapshot(now.AddMinutes(2), written, second);
            Assert.Equal("报工待回写", store.Refresh().Items[0].Status);
            written = written with { UpdateProgress = ["测试区", "88"] };
            Snapshot(now.AddMinutes(3), written, second);
            Assert.Equal("待更新正式区", store.Refresh().Items[0].Status);

            now = now.AddMinutes(4);
            store.AddUpdate(first.Id, "预发区");
            store.AddUpdate(first.Id, "预发区");
            var staging = Assert.Single(Assert.Single(store.Refresh().History).UpdateHistory.Where(update => !update.FromReport));
            Assert.Equal("预发区", staging.Area);
            Assert.Equal(now, staging.RecordedAt);
            Assert.False(staging.Confirmed);
            Snapshot(now, written with { UpdateProgress = ["88", "测试区", "预发区"] }, second);
            var staged = Assert.Single(store.Refresh().History);
            Assert.False(staged.IsComplete);
            Assert.All(staged.UpdateHistory, update => Assert.True(update.Confirmed));
            store.AddUpdate(first.Id, "正式区");
            Assert.False(Assert.Single(store.Refresh().History).IsComplete);

            var published = written with { UpdateProgress = ["88", "测试区", "预发区", "正式区"] };
            Snapshot(now.AddMinutes(1), published, second);
            var completed = Assert.Single(store.Refresh().Items.Where(item => item.IsComplete));
            Assert.Equal(today, completed.OverdueSince);
            Assert.Equal(4, completed.UpdateHistory.Count);
            Assert.All(completed.UpdateHistory, update => Assert.True(update.Confirmed));

            Snapshot(now, written, second);
            Assert.Single(store.Refresh().Items.Where(item => item.IsComplete));
            Snapshot(now.AddMinutes(2), published with { Assignee = "另一个人" }, second with { Assignee = "另一个人" });
            var restored = new SmesWorkItemStore(account, new LifeDataService(Path.Combine(fullPath, "test.db")), fullPath, () => now).Refresh();
            Assert.Empty(restored.Items);
            Assert.Equal(completed.UpdateHistory, Assert.Single(restored.History).UpdateHistory);
            Assert.Throws<InvalidOperationException>(() => store.AddUpdate(first.Id, "88"));

            var externallyReported = written with { Id = "r5", UpdateProgress = ["测试区"] };
            Snapshot(now.AddMinutes(3), externallyReported);
            var deployment = Assert.Single(store.Refresh().Items);
            Assert.Equal("待更新正式区", deployment.Status);
            Assert.Equal(IslandIndicatorState.Idle, deployment.GetReminderIndicator(now));
            Assert.Empty(store.ReadPendingReminders());
            Assert.Null(deployment.ActiveOverdueSince);
            store.AddUpdate(externallyReported.Id, "正式区");
            Snapshot(now.AddMinutes(4), externallyReported with { UpdateProgress = ["测试区", "正式区"] });
            Assert.Equal("r5", Assert.Single(store.Refresh().Items.Where(item => item.IsComplete)).Source.Id);
            Assert.Contains(store.Refresh().History, item => item.Source.Id == "r5" && Assert.Single(item.UpdateHistory).Confirmed);
            Write("connection.json", new SmesConnection("other@example.test", assignee));
            Assert.Throws<InvalidOperationException>(() => store.Refresh());
            var scoped = Directory.CreateDirectory(Path.Combine(fullPath, "accounts", account.Account!.UserId.ToString())).FullName;
            var legacyQueue = File.ReadAllText(Path.Combine(fullPath, "outbox.json"));
            File.WriteAllText(Path.Combine(scoped, "connection.json"), JsonSerializer.Serialize(new SmesConnection(email, assignee), Json));
            File.WriteAllText(Path.Combine(scoped, "snapshot.json"), JsonSerializer.Serialize(new SmesSnapshot(assignee, now.AddDays(1), [second]), Json));
            Assert.Equal(second.Id, Assert.Single(store.Refresh().Items).Source.Id);
            Assert.True(File.Exists(Path.Combine(scoped, "outbox.json")));
            Assert.Equal(legacyQueue, File.ReadAllText(Path.Combine(fullPath, "outbox.json")));

            void Snapshot(DateTimeOffset at, params SmesSourceRecord[] rows) => Write("snapshot.json", new SmesSnapshot(assignee, at, rows));
            void Write<T>(string file, T value) => File.WriteAllText(Path.Combine(fullPath, file), JsonSerializer.Serialize(value, Json));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(fullPath));
            Assert.StartsWith("chrono-smes-test-", Path.GetFileName(fullPath));
            Directory.Delete(fullPath, recursive: true);
        }
    }

    [Fact]
    public async Task ServerBindingHandlesNewAccountsReassignmentAndRevocation()
    {
        const string email = "new-user@example.test";
        const string url = "https://shimo.im/tables/test?table=sheet&view=v";
        var root = Directory.CreateTempSubdirectory("chrono-smes-binding-");
        try
        {
            var handler = new AccountHandler();
            using var account = new CloudAccountClient(Path.Combine(root.FullName, "session"), handler);
            await account.LoginAsync(email, "test-only-password");
            var current = account.Account!;
            var store = new SmesWorkItemStore(account, new LifeDataService(Path.Combine(root.FullName, "test.db")),
                root.FullName, () => DateTimeOffset.UtcNow);
            void SetRemote(string? name) => handler.Binding = new(current.UserId, name, name is null ? null : url);

            SetRemote(null);
            await store.SynchronizeAutomaticallyAsync(default);
            Assert.Contains("联系管理员", store.LastSyncMessage);
            Assert.Throws<InvalidOperationException>(() => store.Refresh());

            SetRemote("新执行人甲");
            await store.RefreshServerBindingAsync(current, default);
            Assert.Empty(store.Refresh().Items);
            var accountRoot = Path.Combine(root.FullName, "accounts");
            var dirA = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(accountRoot, "connection.json", SearchOption.AllDirectories)))!;
            var sample = new SmesSourceRecord("r1", "新执行人甲", "缓存单", null, null, null, "7.0",
                DateOnly.FromDateTime(DateTime.Today), "进行中", null, null, null, null);
            File.WriteAllText(Path.Combine(dirA, "snapshot.json"), JsonSerializer.Serialize(new SmesSnapshot(sample.Assignee, DateTimeOffset.UtcNow, [sample]), Json));
            Assert.Single(store.Refresh().Items);
            store.AddUpdate("r1", "88");
            var outbox = File.ReadAllText(Path.Combine(dirA, "outbox.json"));

            SetRemote("新执行人乙");
            await store.RefreshServerBindingAsync(current, default);
            Assert.Empty(store.Refresh().Items);
            Assert.Equal(2, Directory.GetFiles(accountRoot, "connection.json", SearchOption.AllDirectories).Length);
            Assert.Equal(outbox, File.ReadAllText(Path.Combine(dirA, "outbox.json")));
            handler.Binding = new(Guid.NewGuid(), "错误账号", url);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.RefreshServerBindingAsync(current, default));
            SetRemote(null);
            await store.RefreshServerBindingAsync(current, default);
            Assert.Throws<InvalidOperationException>(() => store.Refresh());
            SetRemote("新执行人甲");
            await store.RefreshServerBindingAsync(current, default);
            Assert.Single(store.Refresh().Items);
            Assert.Equal(outbox, File.ReadAllText(Path.Combine(dirA, "outbox.json")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }

    sealed class AccountHandler : HttpMessageHandler
    {
        public SmesServerBinding? Binding { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/island-api/v1/smes/binding")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("Bearer test-access", request.Headers.Authorization?.ToString());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Binding) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new CloudTokens("test-access", "test-refresh", 900, Guid.NewGuid())) });
        }
    }
}
