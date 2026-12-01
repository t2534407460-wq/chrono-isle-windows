namespace ChronoIsle.App.Services.Sync;

public enum SmesCheckStatus { LegacyPending = 0, Confirmed = 1, NotApplicable = 2, Pending = 3 }

public sealed record SmesCheck(string Name, SmesCheckStatus Status, string? Detail)
{
    internal const string TestReportName = "测试报告";
    internal bool IsTestReport => Name == TestReportName;

    internal SmesCheck RestoreUpdateSelection()
    {
        // 旧版用 0 初始化所有模块，有填写内容的旧草稿继续等待核对。
        if (Status == SmesCheckStatus.LegacyPending)
            return this with { Status = IsTestReport || !string.IsNullOrWhiteSpace(Detail) ? SmesCheckStatus.Pending : SmesCheckStatus.NotApplicable };
        if (IsTestReport && Status == SmesCheckStatus.NotApplicable)
            return this with { Status = SmesCheckStatus.Pending };
        return this;
    }
}

public sealed record SmesSourceRecord(string Id, string Assignee, string Title, string? Description, string? Customer,
    string? Ticket, string? Version, DateOnly? DueDate, string Progress, decimal? ProgressPercent,
    DateOnly? ActualFinishDate, string? UpdateDirectory, string? OfficialUpdate = null, string[]? UpdateProgress = null)
{
    internal IReadOnlyList<string> Areas => UpdateProgress ?? (OfficialUpdate?.Trim() == "是" ? ["正式区"] : []);
    internal bool AwaitingProduction => Progress == "已完成" && !Areas.Contains("正式区") &&
        Areas.Any(area => area is "88" or "测试区" or "预发区");
}

public sealed record SmesAreaUpdate(Guid OperationId, string Area, DateTimeOffset RecordedAt, bool FromReport = false, bool Confirmed = false);

public sealed record SmesReport(Guid OperationId, string RecordId, string Assignee, string? ExpectedVersion,
    DateOnly ActualFinishDate, string UpdateDirectory, decimal? PriorPercent, DateOnly? PriorFinishDate, string? PriorDirectory,
    bool RequiresDefaultUpdates = false)
{
    public string Progress => "已完成";
    public int ProgressPercent => 100;

    internal bool Matches(SmesSourceRecord source) => SmesWorkItem.NormalizeVersion(source.Version) == SmesWorkItem.NormalizeVersion(ExpectedVersion) &&
        source.Progress == Progress && source.ProgressPercent == ProgressPercent &&
        source.ActualFinishDate == ActualFinishDate && NormalizeLines(source.UpdateDirectory) == NormalizeLines(UpdateDirectory) &&
        (!RequiresDefaultUpdates || SmesWorkItem.ReportAreas.All(source.Areas.Contains));

    static string NormalizeLines(string? value) => (value ?? "").ReplaceLineEndings("\n").Trim();
}

public sealed record SmesWorkItem(SmesSourceRecord Source, SmesCheck[] Checks, DateOnly? OverdueSince = null,
    DateOnly? MissedDueDate = null, SmesReport? Report = null, bool ReportWritten = false, SmesAreaUpdate[]? Updates = null)
{
    public const string Category = "sMES单";
    internal const string NavigationKind = "smes";
    internal static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    internal static readonly string[] ReportAreas = ["88", "测试区"];
    internal static readonly string[] UpdateAreas = ["88", "测试区", "预发区", "正式区"];
    internal IReadOnlyList<SmesAreaUpdate> UpdateHistory => Updates ?? [];
    internal bool HasLocalUpdates => Report is not null || UpdateHistory.Count > 0;
    public bool IsComplete => (Report is null ? Source.Progress == "已完成" : ReportWritten) && Source.Areas.Contains("正式区");
    internal bool NeedsReport => Report is null && !ReportWritten && IsAssignedWork(Source.Progress);
    internal bool ReportPendingSync => Report is not null && !ReportWritten;
    internal bool NeedsProductionUpdate => IsPendingInWorkbench && !ReportPendingSync && (Source.Progress == "已完成" || ReportWritten);
    internal bool IsPendingInWorkbench => !IsComplete && (IsAssignedWork(Source.Progress) || Source.AwaitingProduction || Report is not null ||
        (HasLocalUpdates && Source.Progress == "已完成"));
    public string Status => IsComplete ? "已完成" : ReportPendingSync ? "报工待回写" :
        Source.Progress == "已完成" || ReportWritten ? "待更新正式区" : Source.Progress;
    public bool CanEdit => NeedsReport && Template(Source.Version).Count > 0;

    internal bool HasReportDeadline => NeedsReport && Source.DueDate is not null && !Source.Areas.Contains("测试区");
    // OverdueSince 保存首次逾期历史，当前状态按最新截止日期重新判断。
    internal DateOnly AsOf { get; init; } = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(BusinessOffset).DateTime);
    internal DateOnly? ActiveOverdueSince => HasReportDeadline && Source.DueDate is { } due && due < AsOf ? due.AddDays(1) : null;

    // 石墨只有截止日期，按北京时间当天结束判断临期和逾期。
    internal DateTimeOffset? ReminderDeadline => HasReportDeadline && Source.DueDate is { } date
        ? new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), BusinessOffset)
        : null;

    public IslandIndicatorState GetReminderIndicator(DateTimeOffset now)
    {
        if (!NeedsReport) return IslandIndicatorState.Idle;
        if (ReminderDeadline is not { } deadline) return IslandIndicatorState.PendingTodo;
        if (now > deadline) return IslandIndicatorState.OverdueTodo;
        return deadline - now <= TimeSpan.FromHours(1) ? IslandIndicatorState.DueSoonTodo : IslandIndicatorState.PendingTodo;
    }

    public static bool IsAssignedWork(string progress) => progress is "待开始" or "进行中";

    internal static string? NormalizeVersion(string? version) => version?.Trim() switch
    {
        "70" => "7.0",
        "71" => "7.1",
        var value => value
    };

    internal static string? ChecklistVersion(string? version)
    {
        if (!Version.TryParse(NormalizeVersion(version), out var parsed)) return null;
        return (parsed.Major, parsed.Minor) switch
        {
            (7, 0 or 1) => "7.0 / 7.1",
            (6, 0) => "6.0",
            (6, >= 1) => "6.1+",
            (3, >= 2) => "3.2+",
            _ => null
        };
    }

    public static IReadOnlyList<string> Template(string? version) => ChecklistVersion(version) switch
    {
        "7.0 / 7.1" => ["BP定版", "页面设计定版", "数据模型定版", "标签定版", "视图定版", "API更新", "代码推送", "测试报告"],
        "6.0" => ["Models更新", "Forms更新", "Resources更新", "API更新", "API代码推送", "添加TBLSYSFUNCTION", "添加菜单", "添加菜单权限", "添加报工权限", "前端包", "后端dll更新", "代码推送", "测试报告"],
        "6.1+" => ["Models更新", "Forms更新", "Resources更新", "API更新", "添加TBLSYSFUNCTION", "添加H5MenuSetting", "添加菜单权限", "添加报工权限", "前端包", "后端dll更新", "代码推送", "测试报告"],
        "3.2+" => ["群组权限", "添加TBLSYSFUNCTION", "前端包", "后端dll更新", "代码推送", "测试报告"],
        _ => []
    };

    internal SmesWorkItem Refresh(SmesSourceRecord source, DateOnly today)
    {
        var template = Template(source.Version);
        var checks = Report is not null || template.SequenceEqual(Checks.Select(check => check.Name))
            ? Checks : template.Select(name => new SmesCheck(name,
                name == SmesCheck.TestReportName ? SmesCheckStatus.Pending : SmesCheckStatus.NotApplicable, null)).ToArray();
        var updates = Updates?.Select(update => !update.Confirmed && source.Areas.Contains(update.Area)
            ? update with { Confirmed = true } : update).ToArray();
        var item = this with { Source = source, AsOf = today, Checks = checks, Updates = updates, ReportWritten = ReportWritten || Report?.Matches(source) == true };
        // 预计完成日期是报工截止日。正式区发布晚于报工时，保留原来的逾期结论。
        var workDate = Report?.ActualFinishDate ?? (IsAssignedWork(source.Progress) ? today : source.ActualFinishDate);
        if (item.OverdueSince is null && !source.Areas.Contains("测试区") && source.DueDate is { } due && workDate > due)
            item = item with { OverdueSince = due.AddDays(1), MissedDueDate = due };
        return item;
    }

    internal SmesWorkItem SaveChecks(IReadOnlyList<SmesCheck> checks)
    {
        if (!CanEdit || !checks.Select(check => check.Name).SequenceEqual(Checks.Select(check => check.Name)))
            throw new InvalidOperationException("石墨记录或清单已变更，请刷新后重新确认。");
        return this with { Checks = checks.Select(check => check with { Detail = check.Detail?.Trim() }).ToArray() };
    }

    internal SmesWorkItem ConfirmReport(DateTimeOffset timestamp)
    {
        if (!CanEdit) throw new InvalidOperationException("石墨记录或清单已变更，请刷新后重新确认。");
        if (ReportChecklistIssue(Checks) is { } issue) throw new InvalidOperationException(issue);

        var directory = string.Join("\n", Checks.Where(check => check.Status == SmesCheckStatus.Confirmed &&
            !string.IsNullOrWhiteSpace(check.Detail)).Select(check => $"{check.Name}：{check.Detail}"));
        var today = DateOnly.FromDateTime(timestamp.ToOffset(BusinessOffset).DateTime);
        var updates = ReportAreas.Select(area => new SmesAreaUpdate(Guid.NewGuid(), area, timestamp,
            FromReport: true, Confirmed: Source.Areas.Contains(area)));
        return Refresh(Source, today) with
        {
            Report = new(Guid.NewGuid(), Source.Id, Source.Assignee, Source.Version, today, directory,
                Source.ProgressPercent, Source.ActualFinishDate, Source.UpdateDirectory, RequiresDefaultUpdates: true),
            Updates = [.. UpdateHistory, .. updates]
        };
    }

    internal static string? ReportChecklistIssue(IReadOnlyList<SmesCheck> checks)
    {
        var missingReport = !checks.Any(check => check.IsTestReport && !string.IsNullOrWhiteSpace(check.Detail));
        var pending = checks.Where(check => check.Status != SmesCheckStatus.Confirmed &&
            (check.IsTestReport || check.Status != SmesCheckStatus.NotApplicable))
            .Select(check => check.Name).ToArray();
        if (!missingReport && pending.Length == 0) return null;

        var messages = new List<string>();
        if (missingReport) messages.Add("请填写测试报告文件名、路径或链接");
        if (pending.Length > 0) messages.Add($"请完成核对（{string.Join("、", pending)}）");
        return string.Join("。", messages) + "。";
    }

    internal SmesWorkItem AddUpdate(string area, DateTimeOffset timestamp)
    {
        if (!UpdateAreas.Contains(area)) throw new InvalidOperationException("请选择有效的更新区域。");
        if (Source.Areas.Contains(area) || UpdateHistory.Any(update => update.Area == area && !update.Confirmed)) return this;
        return this with { Updates = [.. UpdateHistory, new SmesAreaUpdate(Guid.NewGuid(), area, timestamp)] };
    }
}
