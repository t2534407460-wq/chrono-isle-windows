using System.IO;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ChronoIsle.App.Services.Persistence;
using Microsoft.Data.Sqlite;

namespace ChronoIsle.App.Services.Sync;

public sealed record SmesConnection(string Email, string Assignee, string? Url = null, string? EgoBrowser = null, bool Automatic = false);
public sealed record SmesSnapshot(string Assignee, DateTimeOffset CapturedAt, SmesSourceRecord[] Records, Guid? RunId = null);
public sealed record SmesWorkItems(IReadOnlyList<SmesWorkItem> Items, DateTimeOffset? LastSnapshot, IReadOnlyList<SmesWorkItem> History, string? Scope = null);

public sealed class SmesWorkItemStore
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    readonly CloudAccountClient account;
    readonly IDbWriteQueue queue;
    readonly Func<DateTimeOffset> now;
    readonly SemaphoreSlim browserGate = new(1, 1);

    public string DirectoryPath { get; }
    public string? LastSyncMessage { get; private set; }
    internal Guid? ReminderOwner => account.Account?.UserId;

    public SmesWorkItemStore(CloudAccountClient account, LifeDataService data)
        : this(account, data, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChronoIsle", "SmesSync"),
            () => DateTimeOffset.UtcNow) { }

    public SmesWorkItemStore(CloudAccountClient account, LifeDataService data, string directoryPath, Func<DateTimeOffset> now)
    {
        this.account = account;
        this.now = now;
        DirectoryPath = directoryPath;
        queue = LifeDataStoreRuntimeRegistry.GetOrCreate(data.DatabasePath).WriteQueue;
        queue.Execute(unit =>
        {
            using var command = Command(unit, """
                CREATE TABLE IF NOT EXISTS smes_work_items(owner TEXT NOT NULL,id TEXT NOT NULL,payload TEXT NOT NULL,visible INTEGER NOT NULL,PRIMARY KEY(owner,id));
                CREATE TABLE IF NOT EXISTS smes_work_imports(owner TEXT PRIMARY KEY,assignee TEXT NOT NULL,captured_at TEXT NOT NULL);
                """);
            command.ExecuteNonQuery();
        });
    }

    public SmesWorkItems Refresh()
    {
        var (owner, assignee) = Binding();
        var snapshot = Read<SmesSnapshot>(owner, "snapshot.json");
        if (snapshot is not null) Validate(snapshot, assignee);

        return queue.Execute(unit =>
        {
            RequireCurrentOwner(owner);
            var last = LastImport(unit, owner, assignee);
            if (snapshot is not null && (last is null || snapshot.CapturedAt > last))
            {
                Apply(unit, owner, snapshot, Today());
                last = snapshot.CapturedAt;
            }
            var today = Today();
            var items = ReadItems(unit, owner, includeHidden: false).Where(item => item.Source.Assignee == assignee)
                .Select(item => item with { AsOf = today }).ToArray();
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                if (!item.HasReportDeadline || item.OverdueSince is not null || !(item.Source.DueDate < today)) continue;
                items[index] = item.Refresh(item.Source, today);
                Save(unit, owner, items[index], true);
            }
            var history = ReadItems(unit, owner, includeHidden: true).Where(item => item.Source.Assignee == assignee && item.HasLocalUpdates)
                .Select(item => item with { AsOf = today })
                .OrderByDescending(item => item.UpdateHistory.LastOrDefault()?.RecordedAt ??
                    new DateTimeOffset((item.Report?.ActualFinishDate ?? DateOnly.MinValue).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero))
                .ToArray();
            WriteOutbox(owner, assignee, items);
            return new SmesWorkItems(items.OrderBy(item => item.IsComplete).ThenBy(item => item.Source.DueDate is null)
                .ThenBy(item => item.Source.DueDate).ThenBy(item => item.Source.Title, StringComparer.CurrentCulture).ToArray(), last, history, owner);
        });
    }

    public void SaveChecks(string id, IReadOnlyList<SmesCheck> checks, string? scope = null) => Update(id, scope, item => item.SaveChecks(checks));

    internal IReadOnlyList<SmesWorkItem> ReadPendingReminders()
    {
        var (owner, assignee) = Binding();
        return queue.Execute(unit =>
        {
            RequireCurrentOwner(owner);
            // 灵动岛只读已导入的事项，刷新状态灯时不触发同步或报工。
            return ReadItems(unit, owner, includeHidden: false)
                .Where(item => item.Source.Assignee == assignee && item.NeedsReport).ToArray();
        });
    }

    public void ConfirmReport(string id, IReadOnlyList<SmesCheck> checks, string? scope = null) =>
        Update(id, scope, item => item.SaveChecks(checks).ConfirmReport(now()));

    public void AddUpdate(string id, string area, string? scope = null) => Update(id, scope, item => item.AddUpdate(area, now()));

    public async Task SynchronizeAutomaticallyAsync(CancellationToken cancellationToken)
    {
        if (account.Account is null) return;
        try
        {
            LastSyncMessage = await SynchronizeAsync(true, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            LastSyncMessage = ex is InvalidOperationException ? ex.Message : "石墨同步未完成，请检查本机连接配置。";
        }
    }

    public Task<string> SynchronizeAsync(CancellationToken cancellationToken = default) => SynchronizeAsync(false, cancellationToken);

    async Task<string> SynchronizeAsync(bool automatic, CancellationToken cancellationToken)
    {
        if (!await browserGate.WaitAsync(0, cancellationToken)) return "正在同步石墨，请稍等。";
        try
        {
            var current = account.Account ?? throw new InvalidOperationException("请先登录时屿账号。");
            var remote = await RefreshServerBindingAsync(current, cancellationToken);
            if (remote.Assignee is null) return LastSyncMessage = Unbound;
            var (owner, _) = Binding();
            RequireCurrentOwner(owner);
            var settings = Read<SmesConnection>(owner, "connection.json")!;
            if (settings?.Assignee?.Trim() != remote.Assignee || settings.Url != remote.Url ||
                !string.Equals(settings.Email?.Trim(), current.Email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("本机连接已变化，请重新同步以取得服务器绑定。");
            if (automatic && !settings.Automatic) return LastSyncMessage ?? "";
            if (string.IsNullOrWhiteSpace(settings.Url)) return "尚未配置石墨表格地址。";
            var modulePath = Path.Combine(AppContext.BaseDirectory, "Integrations", "smes-shimo.mjs");
            if (!File.Exists(modulePath)) throw new InvalidOperationException("缺少石墨同步组件，请重新安装时屿。");
            var browser = FindEgoBrowser(settings.EgoBrowser) ??
                throw new InvalidOperationException("已绑定石墨执行人，请安装 Ego Lite 后再同步。");
            await Task.Run(Refresh, cancellationToken);
            RequireCurrentOwner(owner);
            var runId = Guid.NewGuid();
            var options = JsonSerializer.Serialize(new { directory = OwnerDirectory(owner), allowWrite = true, runId }, Json);
            var script = $"globalThis.chronoSmesSync={options}; await import({JsonSerializer.Serialize(new Uri(modulePath).AbsoluteUri)});";
            var start = new ProcessStartInfo(browser)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add("nodejs");
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(script);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Ego Lite 同步。");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            string output;
            string error;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                output = await stdout.WaitAsync(timeout.Token);
                error = await stderr.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                if (!cancellationToken.IsCancellationRequested)
                    throw new InvalidOperationException("石墨同步超时，已保留上次同步结果。");
                throw;
            }
            if (process.ExitCode != 0)
            {
                Debug.WriteLine(error);
                throw new InvalidOperationException(BrowserSyncError(error));
            }
            RequireCurrentOwner(owner);
            if (Read<SmesSnapshot>(owner, "snapshot.json")?.RunId != runId)
                throw new InvalidOperationException("本次同步未取得新的石墨快照，已保留上次同步结果。");
            await Task.Run(Refresh, cancellationToken);
            return LastSyncMessage = output.Split('\n').Select(line => line.Trim()).LastOrDefault(line => line.StartsWith("石墨同步读取", StringComparison.Ordinal)) ?? "石墨同步完成。";
        }
        catch (System.Net.Http.HttpRequestException ex) { throw new InvalidOperationException("无法连接时屿服务器，石墨同步已暂停。", ex); }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        { throw new InvalidOperationException("获取石墨绑定超时，请稍后重试。", ex); }
        finally { browserGate.Release(); }
    }

    internal static string BrowserSyncError(string error)
    {
        if (error.Contains("Task space", StringComparison.OrdinalIgnoreCase) && error.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            return "Ego Lite 同步工作区已关闭，已保留上次同步结果。请重新同步石墨。";
        var line = error.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("Error: ", StringComparison.Ordinal));
        var message = line is null ? null : line[(line.LastIndexOf("Error: ", StringComparison.Ordinal) + 7)..];
        return message is { Length: > 0 and < 220 } && message[0] is >= '\u4e00' and <= '\u9fff'
            ? message : "石墨同步未完成。请确认 Ego Lite 已登录并能打开指定表格。";
    }

    void Update(string id, string? scope, Func<SmesWorkItem, SmesWorkItem> update)
    {
        var (owner, assignee) = Binding();
        if (scope is not null && scope != owner) throw new InvalidOperationException("石墨执行人绑定已变化，请重新打开事项。");
        Refresh(); // 先合并最新责任人及版本，避免对已转派或变更版本的记录报工。
        queue.Execute(unit =>
        {
            RequireCurrentOwner(owner);
            using var command = Command(unit, "SELECT payload FROM smes_work_items WHERE owner=$owner AND id=$id AND visible=1", ("$owner", owner), ("$id", id));
            var item = command.ExecuteScalar() is string json ? DeserializeItem(json) : null;
            if (item?.Source.Assignee != assignee) throw new InvalidOperationException("此需求已不在当前账号的事项中。");
            Save(unit, owner, update(item), true);
        });
        Refresh();
    }

    static void Apply(IUnitOfWork unit, string owner, SmesSnapshot snapshot, DateOnly today)
    {
        var prior = ReadItems(unit, owner, includeHidden: true).ToDictionary(item => item.Source.Id, StringComparer.Ordinal);
        using var hide = Command(unit, "UPDATE smes_work_items SET visible=0 WHERE owner=$owner", ("$owner", owner));
        hide.ExecuteNonQuery();
        foreach (var row in snapshot.Records)
        {
            if (row.Assignee != snapshot.Assignee) continue;
            prior.TryGetValue(row.Id, out var item);
            var visible = SmesWorkItem.IsAssignedWork(row.Progress) || row.AwaitingProduction || item?.HasLocalUpdates == true;
            if (!visible && item is null) continue;
            var updated = (item ?? new(row, [])).Refresh(row, today);
            Save(unit, owner, updated, visible);
        }

        using var remember = Command(unit, """
            INSERT INTO smes_work_imports(owner,assignee,captured_at) VALUES($owner,$assignee,$at)
            ON CONFLICT(owner) DO UPDATE SET assignee=excluded.assignee,captured_at=excluded.captured_at
            """, ("$owner", owner), ("$assignee", snapshot.Assignee), ("$at", snapshot.CapturedAt.ToString("O")));
        remember.ExecuteNonQuery();
    }

    static void Validate(SmesSnapshot snapshot, string assignee)
    {
        if (snapshot.Assignee != assignee || snapshot.CapturedAt == default || snapshot.Records is null ||
            snapshot.Records.Any(row => row is null || string.IsNullOrWhiteSpace(row.Id) || string.IsNullOrWhiteSpace(row.Assignee) || row.Progress is null) ||
            snapshot.Records.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Records.Length)
            throw new InvalidDataException("石墨快照的执行人或记录标识无效，已保留上一次同步结果。");
    }

    internal static string? FindEgoBrowser(string? configured)
    {
        const string exe = "ego-browser.exe";
        if (configured is not null && Path.IsPathFullyQualified(configured) && File.Exists(configured) &&
            string.Equals(Path.GetFileName(configured), exe, StringComparison.OrdinalIgnoreCase)) return configured;

        var active = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "ego", "active_version_dir", exe);
        if (File.Exists(active)) return active;
        foreach (var root in new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Citro Labs", "ego lite", "Application"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "ego lite", "Application") })
        {
            if (!Directory.Exists(root)) continue;
            var installed = Directory.EnumerateDirectories(root)
                .OrderByDescending(p => Version.TryParse(Path.GetFileName(p), out var version) ? version : null)
                .Select(p => Path.Combine(p, exe)).FirstOrDefault(File.Exists);
            if (installed is not null) return installed;
        }
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => p.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(p => Path.Combine(p, exe)).FirstOrDefault(File.Exists);
    }

    const string Unbound = "服务器尚未给当前时屿账号绑定石墨执行人，请联系管理员。";
    sealed record CachedBinding(SmesServerBinding Binding, bool UsesOriginalDirectory);

    string BindingPath(Guid owner) => Path.Combine(DirectoryPath, "accounts", owner.ToString(), "server-binding.json");

    static string Scope(CachedBinding cached)
    {
        var binding = cached.Binding;
        if (cached.UsesOriginalDirectory) return binding.OwnerId.ToString();
        // Separate queues and item history when the administrator assigns a different person or table.
        var identity = JsonSerializer.SerializeToUtf8Bytes(new[] { binding.Assignee, binding.Url }, Json);
        var hash = System.Security.Cryptography.SHA256.HashData(identity);
        return binding.OwnerId + "_" + Convert.ToHexString(hash);
    }

    internal async Task<SmesServerBinding> RefreshServerBindingAsync(CloudAccount current, CancellationToken ct)
    {
        var binding = await account.FetchSmesBindingAsync(current.UserId, ct);
        var owner = current.UserId.ToString();
        RequireCurrentOwner(owner);
        var old = Read<SmesConnection>(owner, "connection.json");
        var same = old is not null && string.Equals(old.Email?.Trim(), current.Email, StringComparison.OrdinalIgnoreCase)
            && old.Assignee?.Trim() == binding.Assignee && old.Url == binding.Url;
        var cached = new CachedBinding(binding, same);
        if (binding.Assignee is not null && !same)
        {
            var directory = OwnerDirectory(Scope(cached));
            SaveJson(Path.Combine(directory, "connection.json"), new SmesConnection(current.Email, binding.Assignee, binding.Url, Automatic: true));
        }
        SaveJson(BindingPath(current.UserId), cached);
        return binding;
    }

    static void SaveJson<T>(string path, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    (string Owner, string Assignee) Binding()
    {
        var current = account.Account ?? throw new InvalidOperationException("登录时屿账号后可查看分配给你的 sMES 单。");
        var path = BindingPath(current.UserId);
        if (File.Exists(path))
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var cached = JsonSerializer.Deserialize<CachedBinding>(input, Json);
            if (cached?.Binding.OwnerId != current.UserId) throw new InvalidDataException("服务器绑定缓存与当前账号不符。");
            if (cached.Binding.Assignee is null) throw new InvalidOperationException(Unbound);
            return (Scope(cached), cached.Binding.Assignee);
        }

        // Before the first online refresh, an upgraded installation can still view previously downloaded orders.
        var owner = current.UserId.ToString();
        var binding = Read<SmesConnection>(owner, "connection.json");
        if (binding is null || string.IsNullOrWhiteSpace(binding.Assignee))
            throw new InvalidOperationException("请点击同步石墨，获取当前账号的服务器绑定。");
        if (!string.Equals(binding.Email?.Trim(), current.Email, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前时屿账号未绑定此石墨执行人。");
        return (owner, binding.Assignee.Trim());
    }

    void RequireCurrentOwner(string owner)
    {
        if (account.Account?.UserId.ToString() != owner.Split('_', 2)[0])
            throw new InvalidOperationException("登录账号已变化，请重新打开 sMES 单。");
    }

    DateOnly Today() => DateOnly.FromDateTime(now().ToOffset(SmesWorkItem.BusinessOffset).DateTime);

    string OwnerDirectory(string owner)
    {
        var scoped = Path.Combine(DirectoryPath, "accounts", owner);
        if (owner.Contains('_')) return scoped;
        return File.Exists(Path.Combine(scoped, "connection.json")) ? scoped : DirectoryPath;
    }

    T? Read<T>(string owner, string name)
    {
        var path = Path.Combine(OwnerDirectory(owner), name);
        if (!File.Exists(path)) return default;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<T>(input, Json) ?? throw new InvalidDataException("石墨同步文件内容为空。");
    }

    void WriteOutbox(string owner, string assignee, IReadOnlyList<SmesWorkItem> items)
    {
        RequireCurrentOwner(owner);
        var path = Path.Combine(OwnerDirectory(owner), "outbox.json");
        var pending = items.Where(item => !item.ReportWritten && item.Report is not null && item.Source.Assignee == assignee &&
            SmesWorkItem.NormalizeVersion(item.Report.ExpectedVersion) == SmesWorkItem.NormalizeVersion(item.Source.Version))
            .Select(item => item.Report).ToArray();
        var updates = items.SelectMany(item => item.UpdateHistory.Where(update => !update.Confirmed && !update.FromReport)
            .Select(update => new { RecordId = item.Source.Id, update.OperationId, update.Area })).ToArray();
        var payload = JsonSerializer.Serialize(new { assignee, reports = pending, updates }, Json);
        if (File.Exists(path) && File.ReadAllText(path) == payload) return;

        // SQLite 中的报工回执可重建发件箱，失败重试始终使用同一个报工编号和日期。
        var temporary = path + ".new";
        try
        {
            File.WriteAllText(temporary, payload);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    static DateTimeOffset? LastImport(IUnitOfWork unit, string owner, string assignee)
    {
        using var command = Command(unit, "SELECT captured_at FROM smes_work_imports WHERE owner=$owner AND assignee=$assignee",
            ("$owner", owner), ("$assignee", assignee));
        return command.ExecuteScalar() is string text ? DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    static List<SmesWorkItem> ReadItems(IUnitOfWork unit, string owner, bool includeHidden)
    {
        using var command = Command(unit, "SELECT payload FROM smes_work_items WHERE owner=$owner AND ($hidden=1 OR visible=1)",
            ("$owner", owner), ("$hidden", includeHidden ? 1 : 0));
        using var rows = command.ExecuteReader();
        var result = new List<SmesWorkItem>();
        while (rows.Read()) result.Add(DeserializeItem(rows.GetString(0)));
        return result;
    }

    static SmesWorkItem DeserializeItem(string json)
    {
        var item = JsonSerializer.Deserialize<SmesWorkItem>(json, Json) ?? throw new InvalidDataException("sMES 事项记录无效。");
        return item.Report is null ? item with { Checks = item.Checks.Select(check => check.RestoreUpdateSelection()).ToArray() } : item;
    }

    static void Save(IUnitOfWork unit, string owner, SmesWorkItem item, bool visible)
    {
        using var command = Command(unit, """
            INSERT INTO smes_work_items(owner,id,payload,visible) VALUES($owner,$id,$payload,$visible)
            ON CONFLICT(owner,id) DO UPDATE SET payload=excluded.payload,visible=excluded.visible
            """, ("$owner", owner), ("$id", item.Source.Id), ("$payload", JsonSerializer.Serialize(item, Json)), ("$visible", visible ? 1 : 0));
        command.ExecuteNonQuery();
    }

    static SqliteCommand Command(IUnitOfWork unit, string sql, params (string Name, object Value)[] parameters)
    {
        var command = unit.Connection.CreateCommand();
        command.Transaction = unit.Transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }
}
