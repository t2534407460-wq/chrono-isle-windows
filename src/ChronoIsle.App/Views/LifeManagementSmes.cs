using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using ChronoIsle.App.Services.Sync;
using ComboBox = System.Windows.Controls.ComboBox;

namespace ChronoIsle.App.Views;

public partial class LifeManagementWindow
{
    readonly Button smesTab = new() { Content = SmesWorkItem.Category, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(8, 0, 0, 0) };
    readonly DispatcherTimer smesRefresh = new() { Interval = TimeSpan.FromSeconds(30) };
    long lastWorkbenchScroll;
    int smesRenderVersion;
    bool readingSmes;
    readonly StackPanel smesOverview = new();
    readonly TextBlock smesEmpty = new() { TextWrapping = TextWrapping.Wrap };
    static readonly (string Label, Func<SmesWorkItem, bool> Matches)[] SmesStatusFilters =
    [
        ("全部状态", _ => true),
        ("待报工", item => item.NeedsReport),
        ("报工已逾期", item => item.ActiveOverdueSince is not null),
        ("报工待回写", item => item.ReportPendingSync),
        ("待更新正式区", item => item.NeedsProductionUpdate),
        ("已完成", item => item.IsComplete),
        ("更新待同步", item => item.UpdateHistory.Any(update => !update.Confirmed)),
        ("未标记更新", item => item.Source.Areas.Count == 0),
        .. SmesWorkItem.UpdateAreas.Select(area => ($"{area}已更新", (Func<SmesWorkItem, bool>)(item => item.Source.Areas.Contains(area))))
    ];
    SmesWorkItemStore? smesStore;
    SmesWorkItems? renderedSmes;
    string? renderedSmesMessage;
    bool showingSmes;
    bool showingSmesHistory;

    void InitializeSmes(SmesWorkItemStore? store)
    {
        smesStore = store;
        if (store is null) return;
        SmesStateFilter.ItemsSource = SmesStatusFilters.Select(filter => filter.Label).ToArray();
        SmesStateFilter.SelectedIndex = 0;
        SetThemeResource(smesEmpty, TextBlock.ForegroundProperty, "Brush.TextSecondary");
        smesTab.Style = (Style)FindResource("Button.Secondary");
        smesTab.Click += (_, _) => OpenSmes();
        ((StackPanel)NowTab.Parent).Children.Add(smesTab);
        void TrackScroll(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange != 0) lastWorkbenchScroll = Environment.TickCount64;
        }
        SmesScroller.ScrollChanged += TrackScroll;
        ItemsScroller.ScrollChanged += TrackScroll;
        smesRefresh.Tick += async (_, _) =>
        {
            if (readingSmes || Environment.TickCount64 - lastWorkbenchScroll < 1500) return;
            var version = smesRenderVersion;
            var owner = store.ReminderOwner;
            readingSmes = true;
            try
            {
                var snapshot = await Task.Run(store.Refresh);
                if (!IsLoaded || !smesRefresh.IsEnabled || version != smesRenderVersion || owner != store.ReminderOwner ||
                    Environment.TickCount64 - lastWorkbenchScroll < 1500) return;
                if (showingSmes) RefreshSmes(force: false, snapshot: snapshot);
                else RefreshSmesOverview(snapshot);
            }
            catch (Exception ex) when (IsSmesSyncError(ex))
            {
                if (IsLoaded && version == smesRenderVersion && owner == store.ReminderOwner)
                {
                    smesOverview.Children.Clear();
                    renderedSmes = null;
                    SmesItems.Children.Clear();
                    SmesSyncTime.Text = SmesMatchCount.Text = "";
                    SmesSyncStatus.Text = SmesError(ex);
                    SmesSyncStatus.Visibility = Visibility.Visible;
                }
            }
            finally { readingSmes = false; }
        };
        Closed += (_, _) => smesRefresh.Stop();
    }

    void OpenSmes(string? id = null)
    {
        itemToLocate = string.IsNullOrEmpty(id) ? null : new ItemNavigationTarget(id, SmesWorkItem.NavigationKind);
        showingDay21 = showingArchive = showingRecommendations = false;
        showingSmes = true;
        showingSmesHistory = false;
        if (itemToLocate is not null) ClearSmesFilters();
        selected.Clear();
        if (IsLoaded) RefreshItems();
    }

    void AddSmesItemsToOverview()
    {
        if (smesStore is null) return;
        Items.Children.Add(smesOverview);
        RefreshSmesOverview();
    }

    void RefreshSmesOverview(SmesWorkItems? snapshot = null)
    {
        smesRenderVersion++;
        smesOverview.Children.Clear();
        try
        {
            var current = snapshot ?? smesStore?.Refresh();
            if (current is null) return;
            foreach (var item in current.Items.Where(item => item.IsPendingInWorkbench))
            {
                var row = new Button { Content = $"{item.Source.Title} · {SmesWorkItem.Category} · {SmesStatus(item)}", HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
                row.Click += (_, _) => OpenSmes(item.Source.Id);
                smesOverview.Children.Add(row);
            }
        }
        catch (Exception ex) when (IsSmesSyncError(ex)) { /* The source tab displays the full sync state. */ }
    }

    void RefreshSmes(bool force, string? expandId = null, SmesWorkItems? snapshot = null)
    {
        if (smesStore is null) return;
        smesRenderVersion++;
        try
        {
            var current = snapshot ?? smesStore.Refresh();
            if (current.Scope != renderedSmes?.Scope) force = true;
            // 自动刷新避免覆盖正在编辑的清单。保存和报工前，数据层仍会重新核对石墨快照。
            if (!force && SmesItems.Children.OfType<Expander>().Any(card => card.IsExpanded && card.Tag is true))
            {
                foreach (var card in SmesItems.Children.OfType<Expander>())
                {
                    var prior = (SmesWorkItem)card.DataContext;
                    var latest = current.Items.FirstOrDefault(item => item.Source.Id == prior.Source.Id);
                    if (latest is null || (prior.Source.DueDate == latest.Source.DueDate && prior.ActiveOverdueSince == latest.ActiveOverdueSince)) continue;
                    card.DataContext = latest;
                    card.Header = BuildSmesHeading(latest);
                }
                ApplySmesFilters();
                return;
            }
            if (!force && renderedSmes is { } previous && previous.LastSnapshot == current.LastSnapshot && renderedSmesMessage == smesStore.LastSyncMessage &&
                previous.Items.Select(item => (item.Source.Id, item.ActiveOverdueSince)).SequenceEqual(current.Items.Select(item => (item.Source.Id, item.ActiveOverdueSince)))) return;

            renderedSmes = current;
            renderedSmesMessage = smesStore.LastSyncMessage;
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.TextSecondary");
            Result.Text = "";
            var expandedIds = force ? null : SmesItems.Children.OfType<Expander>().Where(card => card.IsExpanded)
                .Select(card => ((SmesWorkItem)card.DataContext).Source.Id).ToHashSet();
            SmesItems.Children.Clear();
            SmesSyncTime.Text = current.LastSnapshot is { } at ? $"读表于 {at.ToLocalTime():MM-dd HH:mm}" : "等待读表";
            SmesSyncTime.ToolTip = string.Join("\n", new[] { current.LastSnapshot is { } saved ? $"读取石墨表于 {saved.ToLocalTime():yyyy-MM-dd HH:mm}" : null,
                renderedSmesMessage }.Where(text => !string.IsNullOrEmpty(text)));
            var pendingWrites = current.History.Count(item => item.ReportPendingSync || item.UpdateHistory.Any(update => !update.Confirmed));
            var statusNeedsAttention = renderedSmesMessage is { Length: > 0 } syncMessage && syncMessage != "石墨同步完成。" &&
                !syncMessage.EndsWith("，0 条更新待核对或重试。", StringComparison.Ordinal);
            SmesSyncStatus.Text = statusNeedsAttention ? renderedSmesMessage : pendingWrites > 0 ? $"有 {pendingWrites} 条记录等待石墨确认回写。" : "";
            SmesSyncStatus.Visibility = string.IsNullOrEmpty(SmesSyncStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
            SetTabState(SmesPendingTab, !showingSmesHistory);
            SetTabState(SmesHistoryTab, showingSmesHistory);
            var items = showingSmesHistory ? current.History : current.Items.Where(item => item.IsPendingInWorkbench);
            var sourceIds = current.Items.Select(item => item.Source.Id).ToHashSet();
            foreach (var item in items)
            {
                var target = item.Source.Id == expandId;
                var card = BuildSmesCard(item, target || expandedIds?.Contains(item.Source.Id) == true, sourceIds.Contains(item.Source.Id));
                SmesItems.Children.Add(card);
                if (target) Dispatcher.BeginInvoke(new Action(card.BringIntoView), DispatcherPriority.Loaded);
            }
            SmesItems.Children.Add(smesEmpty);
            ApplySmesFilters();
        }
        catch (Exception ex) when (IsSmesSyncError(ex))
        {
            renderedSmes = null;
            SmesItems.Children.Clear();
            SmesSyncTime.Text = SmesMatchCount.Text = "";
            SmesSyncStatus.Visibility = Visibility.Collapsed;
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.TextSecondary");
            Result.Text = SmesError(ex);
        }
    }

    async void SmesSync_Click(object sender, RoutedEventArgs e) => await SyncSmes();

    void SmesPending_Click(object sender, RoutedEventArgs e) => ShowSmesHistory(false);
    void SmesHistory_Click(object sender, RoutedEventArgs e) => ShowSmesHistory(true);

    void ShowSmesHistory(bool history)
    {
        if (showingSmesHistory == history) return;
        showingSmesHistory = history;
        SmesScroller.ScrollToTop();
        RefreshSmes(force: true);
    }

    void SmesClearFilters_Click(object sender, RoutedEventArgs e) => ClearSmesFilters();

    void ClearSmesFilters()
    {
        SmesTicketQuery.Clear();
        SmesCustomerQuery.Clear();
        SmesTitleQuery.Clear();
        SmesStateFilter.SelectedIndex = 0;
    }

    void SmesFilters_Changed(object sender, RoutedEventArgs e)
    {
        if (renderedSmes is null) return;
        SmesScroller.ScrollToTop();
        ApplySmesFilters();
    }

    void ApplySmesFilters()
    {
        var ticket = SmesTicketQuery.Text.Trim();
        var customer = SmesCustomerQuery.Text.Trim();
        var title = SmesTitleQuery.Text.Trim();
        var status = Math.Max(0, SmesStateFilter.SelectedIndex);
        var cards = SmesItems.Children.OfType<Expander>().ToArray();
        var count = 0;
        foreach (var card in cards)
        {
            var item = (SmesWorkItem)card.DataContext;
            var matches = MatchesQuery(item.Source.Ticket, ticket) && MatchesQuery(item.Source.Customer, customer) &&
                MatchesQuery(item.Source.Title, title) && SmesStatusFilters[status].Matches(item);
            card.Visibility = matches ? Visibility.Visible : Visibility.Collapsed;
            if (matches) count++;
        }

        var filtered = status != 0 || ticket.Length > 0 || customer.Length > 0 || title.Length > 0;
        SmesMatchCount.Text = filtered ? $"符合 {count} / {cards.Length} 条" : $"共 {count} 条";
        smesEmpty.Text = filtered ? "没有符合条件的 sMES 单。" : showingSmesHistory ? "暂无时屿更新记录。" : "当前账号没有待处理的 sMES 单。";
        smesEmpty.Visibility = count == 0 && renderedSmes?.LastSnapshot is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    static bool MatchesQuery(string? value, string query) => query.Length == 0 || value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    Expander BuildSmesCard(SmesWorkItem item, bool expanded, bool inSource)
    {
        var card = new Expander { Header = BuildSmesHeading(item), DataContext = item, Tag = inSource && item.CanEdit,
            Style = (Style)FindResource("SmesCard"), Margin = new Thickness(0, 0, 0, 5) };
        card.Expanded += (_, _) => card.Content ??= BuildSmesChecklist(item, inSource);
        card.IsExpanded = expanded;
        return card;
    }

    Grid BuildSmesHeading(SmesWorkItem item)
    {
        var source = item.Source;
        var heading = new Grid { Margin = new Thickness(3, 0, 0, 0) };
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        heading.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        heading.Children.Add(SetThemeResource(new TextBlock
        {
            Text = source.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = source.Title, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
        }, TextBlock.ForegroundProperty, "Brush.TextPrimary"));

        var status = item.ActiveOverdueSince is { } since ? $"{since:MM-dd} 起逾期" : item.Status;
        var statusBrush = item.ActiveOverdueSince is not null ? "Brush.Danger" : item.IsComplete ? "Brush.Success" :
            item.NeedsProductionUpdate ? "Brush.Warning" : item.ReportPendingSync ? "Brush.Reminder" : "Brush.TextTertiary";
        var statusContent = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        statusContent.Children.Add(SetThemeResource(new System.Windows.Shapes.Ellipse
        {
            Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
        }, System.Windows.Shapes.Shape.FillProperty, statusBrush));
        statusContent.Children.Add(SetThemeResource(new TextBlock { Text = status, FontSize = 12 }, TextBlock.ForegroundProperty, "Brush.TextPrimary"));
        var badge = SetThemeResource(new Border
        {
            Child = statusContent, CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, ToolTip = item.ActiveOverdueSince is not null ? item.Status : null
        }, Border.BackgroundProperty, item.IsComplete ? "Brush.AccentSoft" : item.ActiveOverdueSince is not null ? "Brush.DangerSoft" : "Brush.Surface");
        Grid.SetColumn(badge, 1);
        heading.Children.Add(badge);

        AddMetadata(string.Join(" · ", new[] { source.Customer, source.Ticket, SmesWorkItem.NormalizeVersion(source.Version) }.Where(value => !string.IsNullOrWhiteSpace(value))), 0);
        AddMetadata(string.Join(" · ", new[] { source.Areas.Count > 0 ? $"已更新 {string.Join("、", source.Areas)}" : null,
            source.DueDate is { } due ? $"截止 {due:yyyy-MM-dd}" : null }.Where(value => value is not null)), 1);

        void AddMetadata(string text, int column)
        {
            if (text.Length == 0) return;
            var label = SetThemeResource(new TextBlock
            {
                Text = text, ToolTip = text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, column == 0 ? 8 : 0, 0), MaxWidth = column == 0 ? double.PositiveInfinity : 274,
                HorizontalAlignment = column == 0 ? System.Windows.HorizontalAlignment.Stretch : System.Windows.HorizontalAlignment.Right
            }, TextBlock.ForegroundProperty, "Brush.TextSecondary");
            Grid.SetRow(label, 1);
            Grid.SetColumn(label, column);
            heading.Children.Add(label);
        }

        return heading;
    }

    static string SmesStatus(SmesWorkItem item) => item.Status +
        (item.Source.DueDate is { } due ? $" · 截止 {due:yyyy-MM-dd}" : "") +
        (item.ActiveOverdueSince is { } since ? $" · {since:MM-dd} 起逾期" : "");

    StackPanel BuildSmesChecklist(SmesWorkItem item, bool inSource)
    {
        var scope = renderedSmes?.Scope;
        var content = new StackPanel();
        if (!string.IsNullOrWhiteSpace(item.Source.Description))
            content.Children.Add(new TextBlock { Text = item.Source.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        AddSmesUpdateControls(content, item, inSource);
        if (item.Checks.Length == 0)
        {
            content.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(item.Source.Version)
                ? "石墨尚未填写版本。" : $"版本 {SmesWorkItem.NormalizeVersion(item.Source.Version)} 尚未配置确认清单。" });
            return content;
        }

        var canEdit = inSource && item.CanEdit;
        content.Children.Add(SetThemeResource(new TextBlock
        {
            Text = $"本次更新确认清单 · {SmesWorkItem.ChecklistVersion(item.Report?.ExpectedVersion ?? item.Source.Version)}",
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6)
        }, TextBlock.ForegroundProperty, "Brush.TextPrimary"));
        if (canEdit)
            content.Children.Add(SetThemeResource(new TextBlock
            {
                Text = "只需核对本次更新的模块。测试报告每次必填。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8)
            }, TextBlock.ForegroundProperty, "Brush.TextSecondary"));

        var statusTemplate = (DataTemplate)FindResource("SmesChecklistStatus");
        SmesCheckStatus[] moduleStatuses = [SmesCheckStatus.NotApplicable, SmesCheckStatus.Pending, SmesCheckStatus.Confirmed];
        SmesCheckStatus[] reportStatuses = [SmesCheckStatus.Pending, SmesCheckStatus.Confirmed];
        var editors = new List<(string Name, ComboBox Status, TextBox Detail, TextBlock Hint)>();
        foreach (var check in item.Checks)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(134) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new TextBlock { Text = canEdit && check.IsTestReport ? $"{check.Name}（必填）" : check.Name,
                VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var status = new ComboBox { ItemsSource = canEdit && check.IsTestReport ? reportStatuses : moduleStatuses,
                SelectedItem = check.Status == SmesCheckStatus.LegacyPending ? SmesCheckStatus.Pending : check.Status,
                ItemTemplate = statusTemplate, IsEnabled = canEdit, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetName(status, $"{check.Name}确认状态");
            Grid.SetColumn(status, 1);
            row.Children.Add(status);
            var detail = new TextBox { Text = check.Detail ?? "", IsReadOnly = !canEdit, TextWrapping = TextWrapping.Wrap,
                Style = (Style)FindResource("EditableInput") };
            AutomationProperties.SetName(detail, check.IsTestReport ? "测试报告文件名、路径或链接" : $"{check.Name}更新路径或说明");
            var hint = SetThemeResource(new TextBlock { IsHitTestVisible = false, Visibility = Visibility.Collapsed,
                Margin = new Thickness(9, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis }, TextBlock.ForegroundProperty, "Brush.TextSecondary");
            var detailCell = new Grid();
            detailCell.Children.Add(detail);
            detailCell.Children.Add(hint);
            Grid.SetColumn(detailCell, 2);
            row.Children.Add(detailCell);
            content.Children.Add(row);
            editors.Add((check.Name, status, detail, hint));
        }
        if (!canEdit) return content;

        var reportHelp = SetThemeResource(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) },
            TextBlock.ForegroundProperty, "Brush.Danger");
        content.Children.Add(reportHelp);
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var save = new Button { Content = "保存清单", Margin = new Thickness(0, 0, 8, 0) };
        var report = new Button { Content = "报工", Style = (Style)FindResource("Button.Primary") };
        actions.Children.Add(save);
        actions.Children.Add(report);
        content.Children.Add(actions);
        SmesCheck[] ReadChecks() => editors.Select(editor => new SmesCheck(editor.Name,
            editor.Status.SelectedItem is SmesCheckStatus selected ? selected : SmesCheckStatus.Pending, editor.Detail.Text)).ToArray();
        void UpdateReport()
        {
            var checks = ReadChecks();
            for (var index = 0; index < checks.Length; index++)
            {
                var editor = editors[index];
                var check = checks[index];
                var skipped = !check.IsTestReport && check.Status == SmesCheckStatus.NotApplicable;
                var hint = check.IsTestReport ? "测试报告文件名、路径或链接（必填）" : "更新路径或说明（选填）";
                editor.Detail.IsEnabled = !skipped;
                editor.Hint.Text = hint;
                editor.Hint.Visibility = !skipped && editor.Detail.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                AutomationProperties.SetHelpText(editor.Detail, skipped ? "本次不更新" : hint);
                if (check.IsTestReport && string.IsNullOrWhiteSpace(check.Detail))
                    SetThemeResource(editor.Detail, TextBox.BorderBrushProperty, "Brush.Danger");
                else editor.Detail.ClearValue(TextBox.BorderBrushProperty);
            }
            var issue = SmesWorkItem.ReportChecklistIssue(checks);
            report.IsEnabled = issue is null;
            reportHelp.Text = issue ?? "";
            reportHelp.Visibility = issue is null ? Visibility.Collapsed : Visibility.Visible;
        }
        foreach (var editor in editors)
        {
            editor.Status.SelectionChanged += (_, _) => UpdateReport();
            editor.Detail.TextChanged += (_, _) => UpdateReport();
        }
        UpdateReport();
        save.Click += (_, _) => SaveSmes(item.Source.Id, ReadChecks(), false, scope);
        report.Click += async (_, _) =>
        {
            var prompt = new StackPanel();
            prompt.Children.Add(new TextBlock { Text = item.Source.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            prompt.Children.Add(new TextBlock { Text = "石墨将标为已完成、进度 100%，填写报工日期和更新目录，并标记 88 和测试区已更新。",
                Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
            var buttons = new WrapPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            var dialog = DialogLayout.Create("确认报工", this, prompt, buttons, 440, 220);
            var cancel = new Button { Content = "返回清单", IsCancel = true, Style = (Style)FindResource("Button.Secondary") };
            var confirm = new Button { Content = "确认报工", Style = (Style)FindResource("Button.Primary"), Margin = new Thickness(8, 0, 0, 0) };
            confirm.Click += (_, _) => dialog.DialogResult = true;
            buttons.Children.Add(cancel);
            buttons.Children.Add(confirm);
            dialog.Loaded += (_, _) => cancel.Focus();
            if (dialog.ShowDialog() == true && SaveSmes(item.Source.Id, ReadChecks(), true, scope)) await SyncSmes(item.Source.Id);
        };
        return content;
    }

    void AddSmesUpdateControls(StackPanel content, SmesWorkItem item, bool inSource)
    {
        var sections = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var scope = renderedSmes?.Scope;
        if (inSource)
        {
            var actions = new WrapPanel();
            foreach (var area in SmesWorkItem.UpdateAreas)
            {
                var updated = item.Source.Areas.Contains(area);
                var queued = item.UpdateHistory.Any(update => update.Area == area && !update.Confirmed);
                var button = new Button { Content = updated ? $"{area}已更新" : queued ? $"{area}待同步" : $"标记{area}已更新",
                    IsEnabled = !updated && !queued, Margin = new Thickness(0, 0, 8, 6) };
                button.Click += async (_, _) => await AddSmesArea(item.Source.Id, area, scope);
                actions.Children.Add(button);
            }
            sections.Children.Add(actions);
        }
        else
        {
            sections.Children.Add(new TextBlock { Text = "此单已移出当前石墨视图或改派，仍可查看本机更新记录。", TextWrapping = TextWrapping.Wrap });
        }
        foreach (var update in item.UpdateHistory.Reverse())
        {
            var entry = update.FromReport ? "报工" : "手动标记";
            var state = update.Confirmed ? "已同步" : "待同步";
            sections.Children.Add(SetThemeResource(new TextBlock
            {
                Text = $"{update.RecordedAt.ToOffset(SmesWorkItem.BusinessOffset):yyyy-MM-dd HH:mm} · {entry} · {update.Area} · {state}",
                TextWrapping = TextWrapping.Wrap
            }, TextBlock.ForegroundProperty, "Brush.TextSecondary"));
        }
        if (item.Report is { RequiresDefaultUpdates: false } legacy)
            sections.Children.Add(new TextBlock { Text = $"{legacy.ActualFinishDate:yyyy-MM-dd} · 报工" });
        content.Children.Add(sections);
    }

    async Task AddSmesArea(string id, string area, string? scope)
    {
        try
        {
            smesStore!.AddUpdate(id, area, scope);
            RefreshSmes(force: true, id);
        }
        catch (Exception ex) when (IsSmesSyncError(ex))
        {
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.Danger");
            Result.Text = SmesError(ex);
            return;
        }
        await SyncSmes(id);
    }

    bool SaveSmes(string id, SmesCheck[] checks, bool report, string? scope)
    {
        try
        {
            if (report) smesStore!.ConfirmReport(id, checks, scope);
            else smesStore!.SaveChecks(id, checks, scope);
            RefreshSmes(force: true, id);
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.Success");
            Result.Text = report ? "报工已记录，等待石墨同步结果。" : "确认清单已保存。";
            return true;
        }
        catch (Exception ex) when (IsSmesSyncError(ex))
        {
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.Danger");
            Result.Text = SmesError(ex);
            return false;
        }
    }

    async Task SyncSmes(string? itemId = null)
    {
        if (smesStore is null) return;
        try
        {
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.TextSecondary");
            Result.Text = "正在同步石墨…";
            var message = await smesStore.SynchronizeAsync();
            if (!showingSmes || !IsLoaded) return;
            RefreshSmes(force: true, itemId);
            Result.Text = message == renderedSmesMessage ? "" : message;
        }
        catch (Exception ex) when (IsSmesSyncError(ex))
        {
            if (!showingSmes || !IsLoaded) return;
            SetThemeResource(Result, TextBlock.ForegroundProperty, "Brush.Danger");
            Result.Text = SmesError(ex);
        }
    }

    static bool IsSmesSyncError(Exception ex) => ex is InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
        Microsoft.Data.Sqlite.SqliteException or System.ComponentModel.Win32Exception;
    static string SmesError(Exception ex) => ex is JsonException or UnauthorizedAccessException ? "石墨同步文件无法读取，请检查本机同步配置。" : ex.Message;
}
