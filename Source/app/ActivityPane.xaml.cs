using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;

public partial class ActivityPane : UserControl
{
    internal sealed class ActivityRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string Key { get; }
        public ActivityNodeSnapshot Snapshot { get; private set; }

        public ActivityRow(ActivityNodeSnapshot snapshot)
        {
            Key=snapshot.Key;
            Snapshot=snapshot;
        }

        public void Apply(ActivityNodeSnapshot next)
        {
            Snapshot=next;
            // Notify all bound display properties in-place so DataGridRow containers,
            // keyboard focus, selection, and scroll offset stay completely steady.
            PropertyChanged?.Invoke(this,new PropertyChangedEventArgs(string.Empty));
        }

        public ActivityNodeKind Kind=>Snapshot.Kind;
        public Thickness IndentMargin=>new(Snapshot.Depth*18,0,0,0);
        public Visibility ChevronVisibility=>Snapshot.CanExpand?Visibility.Visible:Visibility.Hidden;
        public string ChevronGlyph=>Snapshot.IsExpanded?"▾":"▸";
        public Visibility ConnectionBadgeVisibility=>Snapshot.Kind==ActivityNodeKind.Connection?Visibility.Visible:Visibility.Collapsed;
        public Visibility ProcessDotVisibility=>Snapshot.Kind==ActivityNodeKind.Process?Visibility.Visible:Visibility.Collapsed;
        public Brush ProcessDotBrush=>Appearance.Brush(Snapshot.IsProcessAlive?"Green":"Muted");
        public string DirectionLabel=>Snapshot.DirectionLabel;
        public string Protocol=>Snapshot.Protocol;
        public string DisplayName=>Snapshot.DisplayName;
        public FontWeight TitleWeight=>Snapshot.Kind==ActivityNodeKind.App?FontWeights.SemiBold:FontWeights.Normal;
        public Brush TitleBrush=>Snapshot.Kind==ActivityNodeKind.Process && !Snapshot.IsProcessAlive
            ?Appearance.Brush("Muted"):Appearance.Brush("Ink");
        public string SecondaryLabel=>Snapshot.SecondaryLabel;
        public Visibility SecondaryVisibility=>string.IsNullOrEmpty(Snapshot.SecondaryLabel)?Visibility.Collapsed:Visibility.Visible;
        public string Hostname=>Snapshot.Hostname;
        public string Country=>Snapshot.Country;

        public string DownRateText=>Usage.Rate(Snapshot.DownRateBytes);
        public string UpRateText=>Usage.Rate(Snapshot.UpRateBytes);
        public Brush DownRateBrush=>Appearance.Brush(Snapshot.DownRateBytes>0?"Download":"Muted");
        public Brush UpRateBrush=>Appearance.Brush(Snapshot.UpRateBytes>0?"Upload":"Muted");
        public FontWeight DownRateWeight=>Snapshot.DownRateBytes>0?FontWeights.SemiBold:FontWeights.Normal;
        public FontWeight UpRateWeight=>Snapshot.UpRateBytes>0?FontWeights.SemiBold:FontWeights.Normal;

        // Compact clickable Rule Status pills
        ActivityRuleSummary R=>Snapshot.Rules;
        public string CompactBlockLabel=>R.CompactBlockLabel;
        public Visibility BlockLabelVisibility=>string.IsNullOrEmpty(R.CompactBlockLabel)?Visibility.Collapsed:Visibility.Visible;
        public Brush BlockPillFill=>Appearance.Brush(R.EffectiveBlockIn || R.EffectiveBlockOut?"BadFill":
            !string.IsNullOrEmpty(R.CompactBlockLabel)?"WarnFill":"MainFill");
        public Brush BlockPillEdge=>Appearance.Brush(R.EffectiveBlockIn || R.EffectiveBlockOut?"BadInk":"CardEdge");
        public Brush BlockPillInk=>Appearance.Brush(R.EffectiveBlockIn || R.EffectiveBlockOut?"BadInk":
            !string.IsNullOrEmpty(R.CompactBlockLabel)?"WarnInk":"Muted");
        public string BlockPillTip=>R.CanEditDirect
            ?$"Block rules ({R.ScopeLabel})\nDirect: {R.DirectSummary}\nEffective: {R.EffectiveSummary}\nClick to edit Block In/Out"
            :$"{R.ScopeLabel}\n{R.UnsupportedReason}\nEffective: {R.EffectiveSummary}";
        public string BlockPillA11y=>$"Block rules for {DisplayName}: {(string.IsNullOrEmpty(CompactBlockLabel)?"none":CompactBlockLabel)}";

        public string CompactLimitLabel=>R.CompactLimitLabel;
        public Visibility LimitLabelVisibility=>string.IsNullOrEmpty(R.CompactLimitLabel)?Visibility.Collapsed:Visibility.Visible;
        public Brush LimitPillFill=>Appearance.Brush(
            R.EffectiveLimitInKiB>0 || R.EffectiveLimitOutKiB>0?"NavSelected":
            !string.IsNullOrEmpty(R.CompactLimitLabel)?"WarnFill":"MainFill");
        public Brush LimitPillEdge=>Appearance.Brush(
            R.EffectiveLimitInKiB>0 || R.EffectiveLimitOutKiB>0?"Accent":"CardEdge");
        public Brush LimitPillInk=>Appearance.Brush(
            R.EffectiveLimitInKiB>0 || R.EffectiveLimitOutKiB>0?"Blue":
            !string.IsNullOrEmpty(R.CompactLimitLabel)?"WarnInk":"Muted");
        public string LimitPillTip=>R.CanEditDirect
            ?$"Speed limit ({R.ScopeLabel})\nDirect: {R.DirectSummary}\nEffective: {R.EffectiveSummary}\nClick to quick-edit speed limit"
            :$"{R.ScopeLabel}\n{R.UnsupportedReason}\nEffective: {R.EffectiveSummary}";
        public string LimitPillA11y=>$"Speed limit for {DisplayName}: {(string.IsNullOrEmpty(CompactLimitLabel)?"none":CompactLimitLabel)}";

        public string CompactExtraLabel=>R.CompactExtraLabel;
        public Visibility ExtraPillVisibility=>string.IsNullOrEmpty(R.CompactExtraLabel)?Visibility.Collapsed:Visibility.Visible;
        public string ExtraPillTip=>$"Priority / Quota ({R.ScopeLabel})\nEffective: {R.EffectiveSummary}";

        public string RowToolTip=>$"{R.ScopeLabel}\nDirect: {R.DirectSummary}\nEffective: {R.EffectiveSummary} ({R.StateLabel})"+
            (string.IsNullOrEmpty(R.InheritanceNotice)?"":$"\n{R.InheritanceNotice}");
    }

    internal readonly ObservableCollection<ActivityRow> Rows=new();
    readonly HashSet<string> expandedKeys=new(StringComparer.Ordinal);
    readonly Queue<Sample> chartHistory=new();
    string? selectedKey;
    string sortColumn="Rate";
    bool sortDesc=true;
    bool syncingSelection;
    bool syncingInspector;
    int inlineLastUnit;
    ActivityNodeSnapshot? inlineTarget;
    DateTime lastChartTime=DateTime.UtcNow;

    // Callbacks wired by Dashboard (single source of truth shared with Traffic Rules & Firewall)
    internal Action? RequestRefresh { get; set; }
    internal Action<Cap>? SaveCap { get; set; }
    internal Action<string>? RemoveCap { get; set; }
    internal Action<string,bool>? SetCapEnabled { get; set; }
    internal Action<string>? ResetCapQuota { get; set; }
    internal Action<string,bool>? ToggleFirewallBlock { get; set; }
    internal Action<string,string?>? OpenInTrafficRules { get; set; }
    internal Func<bool>? IsFirewallAvailable { get; set; }

    public ActivityPane()
    {
        InitializeComponent();
        ActivityGrid.ItemsSource=Rows;
        InlineUnitBox.ItemsSource=new[]{"KiB/s","KB/s","MiB/s","Mbps"};
        InlineUnitBox.SelectedIndex=0;
        RulePriorityBox.ItemsSource=new[]{"None","Low (1×)","Normal (2×)","High (4×)"};
        RulePriorityBox.SelectedIndex=0;
        RuleQuotaPeriodBox.ItemsSource=new[]{"Month","Week","Day"};
        RuleQuotaPeriodBox.SelectedIndex=0;
    }

    internal string SearchText
    {
        get => ActivityQuery.Text;
        set => ActivityQuery.Text=value;
    }

    internal bool ActiveOnly
    {
        get => ActivityActiveOnly.IsChecked==true;
        set => ActivityActiveOnly.IsChecked=value;
    }

    internal string SortColumn => sortColumn;
    internal bool SortDescending => sortDesc;
    internal IReadOnlySet<string> ExpandedKeys => expandedKeys;
    internal string? SelectedKey => selectedKey;
    internal ActivityRow? SelectedRow => Rows.FirstOrDefault(r=>r.Key==selectedKey);

    internal void SetExpanded(string key,bool expanded)
    {
        if(expanded) expandedKeys.Add(key);
        else expandedKeys.Remove(key);
    }

    internal void RefreshTheme()
    {
        foreach(var r in Rows) r.Apply(r.Snapshot);
        if(SelectedRow is { } cur) RenderInspector(cur.Snapshot);
    }

    internal void RecordLiveSample(DateTime utcNow,double elapsedSeconds)
    {
        lastChartTime=utcNow;
        var row=SelectedRow;
        if(row==null) return;
        double secs=Math.Max(0.25,elapsedSeconds);
        long downBytes=(long)Math.Round(row.Snapshot.DownRateBytes*secs);
        long upBytes=(long)Math.Round(row.Snapshot.UpRateBytes*secs);
        chartHistory.Enqueue(new Sample(utcNow,new Counters(upBytes,downBytes,0,0),secs));
        while(chartHistory.Count>61) chartHistory.Dequeue();
        RenderChart(row.Snapshot);
    }

    internal void RefreshFromSnapshot(List<ActivityNodeSnapshot> snapshots)
    {
        // Capture current scroll offset & focus before diffing so refresh stays rock-steady.
        var scroll=FindScrollViewer(ActivityGrid);
        double? savedOffset=scroll?.VerticalOffset;

        syncingSelection=true;
        try
        {
            var desiredByKey=new Dictionary<string,ActivityNodeSnapshot>(snapshots.Count,StringComparer.Ordinal);
            foreach(var s in snapshots) desiredByKey[s.Key]=s;

            // Remove vanished rows
            for(int i=Rows.Count-1;i>=0;i--)
            {
                if(!desiredByKey.ContainsKey(Rows[i].Key))
                    Rows.RemoveAt(i);
            }

            // Build lookup of surviving rows
            var existingByKey=new Dictionary<string,ActivityRow>(Rows.Count,StringComparer.Ordinal);
            foreach(var r in Rows) existingByKey[r.Key]=r;

            // Reconcile order & mutate existing row instances in-place (preserves DataGridRow, focus, selection!)
            for(int i=0;i<snapshots.Count;i++)
            {
                var snap=snapshots[i];
                if(existingByKey.TryGetValue(snap.Key,out var row))
                {
                    int curIdx=Rows.IndexOf(row);
                    if(curIdx!=i) Rows.Move(curIdx,i);
                    row.Apply(snap);
                }
                else
                {
                    Rows.Insert(i,new ActivityRow(snap));
                }
            }

            // Keep selection steady without resetting if the exact row instance survived
            var match=selectedKey==null?null:Rows.FirstOrDefault(r=>r.Key==selectedKey);
            if(!ReferenceEquals(ActivityGrid.SelectedItem,match))
                ActivityGrid.SelectedItem=match;
            if(match==null && selectedKey!=null)
            {
                selectedKey=null;
                chartHistory.Clear();
            }
        }
        finally
        {
            syncingSelection=false;
        }

        if(scroll!=null && savedOffset.HasValue && Math.Abs(scroll.VerticalOffset-savedOffset.Value)>0.5)
            scroll.ScrollToVerticalOffset(savedOffset.Value);

        ActivityEmptyText.Visibility=Rows.Count==0?Visibility.Visible:Visibility.Collapsed;

        // Update top-level summary across visible top-level apps
        var apps=snapshots.Where(s=>s.Kind==ActivityNodeKind.App).ToList();
        int totalProcs=apps.Sum(a=>a.ProcessCount);
        int endedProcs=apps.Sum(a=>a.ProcessCount-a.AliveProcessCount);
        int totalConns=apps.Sum(a=>a.ConnectionCount);
        long totalDown=apps.Sum(a=>a.DownRateBytes);
        long totalUp=apps.Sum(a=>a.UpRateBytes);
        string endedPart=endedProcs>0?$" ({endedProcs} ended)":"";
        ActivitySummary.Text=$"{apps.Count:N0} {(apps.Count==1?"app":"apps")} · {totalProcs:N0} {(totalProcs==1?"process":"processes")}{endedPart} · {totalConns:N0} {(totalConns==1?"connection":"connections")} · ↓ {Usage.Rate(totalDown)}  ↑ {Usage.Rate(totalUp)}";

        // Update right-hand inspector without stealing focus
        var current=SelectedRow;
        if(current!=null)
        {
            RenderInspector(current.Snapshot);
            if(inlineTarget!=null && inlineTarget.Key==current.Key)
                inlineTarget=current.Snapshot;
        }
        else
        {
            InspectorBody.Visibility=Visibility.Collapsed;
            InspectorEmptyText.Visibility=Visibility.Visible;
        }
    }

    static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
        {
            var child=VisualTreeHelper.GetChild(root,i);
            if(child is ScrollViewer sv) return sv;
            var nested=FindScrollViewer(child);
            if(nested!=null) return nested;
        }
        return null;
    }

    void QueryChanged(object sender,TextChangedEventArgs e)
    {
        ActivityQueryHint.Visibility=string.IsNullOrEmpty(ActivityQuery.Text)?Visibility.Visible:Visibility.Collapsed;
        RequestRefresh?.Invoke();
    }

    void FilterChanged(object sender,RoutedEventArgs e)=>RequestRefresh?.Invoke();

    void ExpandAllClick(object sender,RoutedEventArgs e)
    {
        foreach(var r in Rows.Where(r=>r.Snapshot.CanExpand).ToList())
            expandedKeys.Add(r.Key);
        RequestRefresh?.Invoke();
        // Second pass expands newly revealed process nodes too
        foreach(var r in Rows.Where(r=>r.Snapshot.CanExpand).ToList())
            expandedKeys.Add(r.Key);
        RequestRefresh?.Invoke();
    }

    void CollapseAllClick(object sender,RoutedEventArgs e)
    {
        expandedKeys.Clear();
        RequestRefresh?.Invoke();
    }

    void ActivityGridSorting(object sender,DataGridSortingEventArgs e)
    {
        e.Handled=true;
        string col=e.Column.SortMemberPath;
        if(string.IsNullOrEmpty(col)) return;
        sortDesc=sortColumn==col?!sortDesc:col is "Down" or "Up" or "Rules";
        sortColumn=col;
        RequestRefresh?.Invoke();
    }

    void ActivityGridSelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncingSelection) return;
        var row=ActivityGrid.SelectedItem as ActivityRow;
        string? nextKey=row?.Key;
        if(nextKey!=selectedKey)
        {
            selectedKey=nextKey;
            chartHistory.Clear();
            if(row!=null)
            {
                // Seed chart immediately with current rate so chart is responsive on selection
                chartHistory.Enqueue(new Sample(lastChartTime,new Counters(row.Snapshot.UpRateBytes,row.Snapshot.DownRateBytes,0,0),1));
            }
            if(InlineEditorCard.Visibility==Visibility.Visible && inlineTarget?.Key!=nextKey)
                CloseInlineEditor(restoreFocus:false);
        }
        if(row!=null) RenderInspector(row.Snapshot);
        else
        {
            InspectorBody.Visibility=Visibility.Collapsed;
            InspectorEmptyText.Visibility=Visibility.Visible;
        }
    }

    void ToggleExpandClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not ActivityRow row || !row.Snapshot.CanExpand) return;
        if(!expandedKeys.Remove(row.Key)) expandedKeys.Add(row.Key);
        RequestRefresh?.Invoke();
        e.Handled=true;
    }

    void ActivityGridDoubleClick(object sender,MouseButtonEventArgs e)
    {
        if(ActivityGrid.SelectedItem is not ActivityRow row) return;
        if(row.Snapshot.CanExpand)
        {
            if(!expandedKeys.Remove(row.Key)) expandedKeys.Add(row.Key);
            RequestRefresh?.Invoke();
        }
        else if(row.Snapshot.Rules.CanEditDirect)
        {
            OpenInlineEditor(row.Snapshot,focusBlock:false);
        }
    }

    void ActivityGridKeyDown(object sender,KeyEventArgs e)
    {
        if(ActivityGrid.SelectedItem is not ActivityRow row) return;
        if(e.Key==Key.Right)
        {
            if(row.Snapshot.CanExpand)
            {
                if(!row.Snapshot.IsExpanded)
                {
                    expandedKeys.Add(row.Key);
                    RequestRefresh?.Invoke();
                }
                else
                {
                    int idx=Rows.IndexOf(row);
                    if(idx>=0 && idx+1<Rows.Count && Rows[idx+1].Snapshot.ParentKey==row.Key)
                        SelectRowAndFocus(Rows[idx+1]);
                }
                e.Handled=true;
            }
        }
        else if(e.Key==Key.Left)
        {
            if(row.Snapshot.CanExpand && row.Snapshot.IsExpanded)
            {
                expandedKeys.Remove(row.Key);
                RequestRefresh?.Invoke();
                e.Handled=true;
            }
            else if(row.Snapshot.ParentKey is { } pKey)
            {
                var parent=Rows.FirstOrDefault(r=>r.Key==pKey);
                if(parent!=null)
                {
                    SelectRowAndFocus(parent);
                    e.Handled=true;
                }
            }
        }
        else if(e.Key==Key.Space && row.Snapshot.CanExpand)
        {
            if(!expandedKeys.Remove(row.Key)) expandedKeys.Add(row.Key);
            RequestRefresh?.Invoke();
            e.Handled=true;
        }
        else if(e.Key==Key.Enter || (e.Key==Key.E && Keyboard.Modifiers==ModifierKeys.Control))
        {
            OpenInlineEditor(row.Snapshot,focusBlock:false);
            e.Handled=true;
        }
    }

    void SelectRowAndFocus(ActivityRow target)
    {
        ActivityGrid.SelectedItem=target;
        ActivityGrid.ScrollIntoView(target);
        ActivityGrid.UpdateLayout();
        if(ActivityGrid.ItemContainerGenerator.ContainerFromItem(target) is DataGridRow dgr)
        {
            dgr.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            dgr.Focus();
        }
    }

    // --- Compact clickable Rule Status column handlers ---

    void RowBlockClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not ActivityRow row) return;
        ActivityGrid.SelectedItem=row;
        OpenInlineEditor(row.Snapshot,focusBlock:true);
        e.Handled=true;
    }

    void RowLimitClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not ActivityRow row) return;
        ActivityGrid.SelectedItem=row;
        OpenInlineEditor(row.Snapshot,focusBlock:false);
        e.Handled=true;
    }

    void RowExtraClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not ActivityRow row) return;
        ActivityGrid.SelectedItem=row;
        RulePriorityBox.Focus();
        e.Handled=true;
    }

    // --- Themed Inline Quick Rule Editor ---

    internal void OpenInlineEditor(ActivityNodeSnapshot snap,bool focusBlock)
    {
        inlineTarget=snap;
        var rules=snap.Rules;
        InlineEditorTitle.Text=focusBlock?"Quick Block / Limit":"Quick Speed Limit";
        InlineEditorScopeBadge.Text=rules.ScopeLabel;
        InlineEditorCard.Visibility=Visibility.Visible;

        if(!rules.CanEditDirect)
        {
            InlineEditorFields.Visibility=Visibility.Collapsed;
            InlineSaveBtn.Visibility=Visibility.Collapsed;
            InlineRemoveBtn.Visibility=Visibility.Collapsed;
            InlineEditorHint.Text=rules.UnsupportedReason+
                (string.IsNullOrEmpty(rules.InheritanceNotice)?"":"\n"+rules.InheritanceNotice);
            InlineEditorHint.Visibility=Visibility.Visible;
            InlineGoToParentBtn.Visibility=rules.GoToNodeKey!=null || rules.GoToRuleKey!=null?Visibility.Visible:Visibility.Collapsed;
            return;
        }

        InlineEditorFields.Visibility=Visibility.Visible;
        InlineSaveBtn.Visibility=Visibility.Visible;
        InlineGoToParentBtn.Visibility=Visibility.Collapsed;

        // Pick sensible default unit matching app's Display Units preference
        int defaultUnit=Usage.Units==UnitMode.DecimalBytes?1:Usage.Units==UnitMode.Bits?3:0;
        inlineLastUnit=defaultUnit;
        InlineUnitBox.SelectedIndex=defaultUnit;
        string unitLabel=(string)InlineUnitBox.SelectedItem;
        InlineDownLabel.Text=$"Download In ({unitLabel})";
        InlineUpLabel.Text=$"Upload Out ({unitLabel})";

        var direct=rules.DirectCap;
        InlineDownBox.Text=ActivityRuleEditor.RateFromKiB(direct?.Download??0,defaultUnit).ToString(CultureInfo.CurrentCulture);
        InlineUpBox.Text=ActivityRuleEditor.RateFromKiB(direct?.Upload??0,defaultUnit).ToString(CultureInfo.CurrentCulture);
        InlineBlockDown.IsChecked=direct?.BlockDownload==true;
        InlineBlockUp.IsChecked=direct?.BlockUpload==true;
        InlineDownBox.IsEnabled=InlineBlockDown.IsChecked!=true;
        InlineUpBox.IsEnabled=InlineBlockUp.IsChecked!=true;
        InlineEnabledCheck.IsChecked=direct?.Enabled??true;
        InlineRemoveBtn.Visibility=direct!=null?Visibility.Visible:Visibility.Collapsed;

        if(!snap.IsProcessAlive && snap.Kind==ActivityNodeKind.Connection)
        {
            InlineEditorHint.Text="This process has ended. Saving stores a rule in Traffic Rules for future matching traffic, but cannot enforce on an ended socket.";
            InlineEditorHint.Visibility=Visibility.Visible;
        }
        else if(!string.IsNullOrEmpty(rules.InheritanceNotice))
        {
            InlineEditorHint.Text=rules.InheritanceNotice;
            InlineEditorHint.Visibility=Visibility.Visible;
        }
        else
        {
            InlineEditorHint.Visibility=Visibility.Collapsed;
        }

        if(focusBlock) InlineBlockDown.Focus();
        else if(InlineDownBox.IsEnabled){InlineDownBox.Focus();InlineDownBox.SelectAll();}
        else InlineBlockDown.Focus();
    }

    void CloseInlineEditor(bool restoreFocus)
    {
        InlineEditorCard.Visibility=Visibility.Collapsed;
        inlineTarget=null;
        if(restoreFocus && SelectedRow is { } row) SelectRowAndFocus(row);
    }

    void InlineEditorKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape)
        {
            CloseInlineEditor(restoreFocus:true);
            e.Handled=true;
        }
        else if(e.Key==Key.Enter && InlineSaveBtn.Visibility==Visibility.Visible)
        {
            InlineSaveClick(sender,e);
            e.Handled=true;
        }
    }

    void InlineUnitChanged(object sender,SelectionChangedEventArgs e)
    {
        if(InlineUnitBox.SelectedIndex<0 || InlineUnitBox.SelectedIndex==inlineLastUnit || InlineUnitBox.SelectedItem is not string unitLabel) return;
        int next=InlineUnitBox.SelectedIndex;
        InlineDownLabel.Text=$"Download In ({unitLabel})";
        InlineUpLabel.Text=$"Upload Out ({unitLabel})";
        if(double.TryParse(InlineDownBox.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var d) && d>=0)
            InlineDownBox.Text=ActivityRuleEditor.RateFromKiB(ActivityRuleEditor.RateToKiB(d,inlineLastUnit),next).ToString(CultureInfo.CurrentCulture);
        if(double.TryParse(InlineUpBox.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var u) && u>=0)
            InlineUpBox.Text=ActivityRuleEditor.RateFromKiB(ActivityRuleEditor.RateToKiB(u,inlineLastUnit),next).ToString(CultureInfo.CurrentCulture);
        inlineLastUnit=next;
    }

    void InlineDirectionToggle(object sender,RoutedEventArgs e)
    {
        InlineDownBox.IsEnabled=InlineBlockDown.IsChecked!=true;
        InlineUpBox.IsEnabled=InlineBlockUp.IsChecked!=true;
    }

    void InlineCancelClick(object sender,RoutedEventArgs e)=>CloseInlineEditor(restoreFocus:true);

    void InlineSaveClick(object sender,RoutedEventArgs e)
    {
        if(inlineTarget is not { } snap || !snap.Rules.CanEditDirect) return;
        if(!double.TryParse(InlineDownBox.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var downVal) || downVal<0 ||
           !double.TryParse(InlineUpBox.Text,NumberStyles.Float,CultureInfo.CurrentCulture,out var upVal) || upVal<0)
        {
            ActivityNotice.Show("Enter valid non-negative numbers for download and upload limits.");
            return;
        }
        int unit=Math.Max(0,InlineUnitBox.SelectedIndex);
        int downKiB=InlineBlockDown.IsChecked==true?0:ActivityRuleEditor.RateToKiB(downVal,unit);
        int upKiB=InlineBlockUp.IsChecked==true?0:ActivityRuleEditor.RateToKiB(upVal,unit);
        if(downKiB is <0 or >1000000 || upKiB is <0 or >1000000)
        {
            ActivityNotice.Show("Limits must convert to between 0 and 1,000,000 KiB/s.");
            return;
        }
        try
        {
            var updated=ActivityRuleEditor.BuildCapUpdate(
                snap.Kind,snap.AppPath,snap.Flow,snap.Rules.DirectCap,
                downloadKiB:downKiB,
                uploadKiB:upKiB,
                blockDownload:InlineBlockDown.IsChecked==true,
                blockUpload:InlineBlockUp.IsChecked==true,
                enabled:InlineEnabledCheck.IsChecked==true);

            if(!updated.HasRule)
            {
                if(snap.Rules.DirectCap is { } existing)
                {
                    RemoveCap?.Invoke(existing.RuleKey);
                    ActivityNotice.Show($"Removed rule for {snap.Rules.ScopeLabel}.",warning:false);
                }
            }
            else
            {
                SaveCap?.Invoke(updated);
                ActivityNotice.Show($"Saved rule for {snap.Rules.ScopeLabel}: ↓ {updated.Describe(false)} · ↑ {updated.Describe(true)}.",warning:false);
            }
            CloseInlineEditor(restoreFocus:true);
        }
        catch(Exception ex)
        {
            ActivityNotice.Show(ex.Message);
        }
    }

    void InlineRemoveClick(object sender,RoutedEventArgs e)
    {
        if(inlineTarget?.Rules.DirectCap is not { } existing) return;
        try
        {
            RemoveCap?.Invoke(existing.RuleKey);
            ActivityNotice.Show($"Removed rule for {inlineTarget.Rules.ScopeLabel}.",warning:false);
            CloseInlineEditor(restoreFocus:true);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    // --- Inspector rendering (Properties separated from Rules) ---

    void RenderChart(ActivityNodeSnapshot snap)
    {
        InspChartDown.Text="↓ "+Usage.Rate(snap.DownRateBytes);
        InspChartUp.Text="↑ "+Usage.Rate(snap.UpRateBytes);
        InspChartLabel.Text=snap.Kind switch
        {
            ActivityNodeKind.App=>$"App traffic · {snap.DisplayName}",
            ActivityNodeKind.Process=>$"Process traffic · PID {snap.Pid}",
            _=>$"Connection traffic · {snap.Endpoint}"
        };
        ActivityChart.Live(chartHistory,Scope.All,60,lastChartTime,false);
    }

    void RenderInspector(ActivityNodeSnapshot snap)
    {
        InspectorEmptyText.Visibility=Visibility.Collapsed;
        InspectorBody.Visibility=Visibility.Visible;

        InspTitle.Text=snap.DisplayName;
        InspScopePill.Text=snap.Kind switch
        {
            ActivityNodeKind.App=>"Application",
            ActivityNodeKind.Process=>"Process (PID)",
            _=>"This connection"
        };
        var r=snap.Rules;
        InspStateText.Text=snap.Kind==ActivityNodeKind.Process
            ?(snap.IsProcessAlive?"Running":"Ended")
            :(r.State==ActivityRuleState.None?"Unrestricted":r.StateLabel);
        InspStateBadge.SetResourceReference(BackgroundProperty,r.EffectiveBlockIn || r.EffectiveBlockOut?"BadFill":
            r.State==ActivityRuleState.Active?"OnlineFill":
            r.State is ActivityRuleState.Paused or ActivityRuleState.ScheduledOutside or ActivityRuleState.WaitingQuota?"WarnFill":"MainFill");
        InspStateText.SetResourceReference(TextBlock.ForegroundProperty,r.EffectiveBlockIn || r.EffectiveBlockOut?"BadInk":
            r.State==ActivityRuleState.Active?"Green":
            r.State is ActivityRuleState.Paused or ActivityRuleState.ScheduledOutside or ActivityRuleState.WaitingQuota?"WarnInk":"Muted");

        RenderChart(snap);
        RenderProperties(snap);
        RenderRules(snap);
    }

    void AddPropertyRow(string label,string value)
    {
        var g=new Grid{Margin=new Thickness(0,0,0,4)};
        g.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(96)});
        g.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(1,GridUnitType.Star)});
        var k=new TextBlock{Text=label,FontSize=11.5,Margin=new Thickness(0,0,6,0)};
        k.SetResourceReference(TextBlock.ForegroundProperty,"Muted");
        var v=new TextBlock{Text=value,FontSize=11.5,TextWrapping=TextWrapping.Wrap};
        v.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
        Grid.SetColumn(v,1);
        g.Children.Add(k);
        g.Children.Add(v);
        PropertiesList.Children.Add(g);
    }

    void RenderProperties(ActivityNodeSnapshot snap)
    {
        PropertiesList.Children.Clear();
        if(snap.Kind==ActivityNodeKind.Connection && snap.Flow is { } f)
        {
            PropertiesHeading.Text="Connection Properties";
            AddPropertyRow("Direction",f.Outgoing?"Outbound (Out ↑)":"Inbound (In ↓)");
            AddPropertyRow("Endpoint",f.Endpoint);
            AddPropertyRow("Local port",f.Key.LocalPort.ToString(CultureInfo.InvariantCulture));
            AddPropertyRow("Protocol",f.Key.Tcp?"TCP":"UDP");
            AddPropertyRow("Observed host",snap.Hostname=="—"?"Not observed in DNS cache":snap.Hostname);
            AddPropertyRow("Country",snap.CountryDetail);
            AddPropertyRow("Network",snap.NetworkLabel);
            AddPropertyRow("Process",$"PID {f.Key.Pid} · {(snap.IsProcessAlive?"Running":"Ended")}");
            AddPropertyRow("Application",snap.AppPath);
            AddPropertyRow("Transfer",$"↓ {Usage.Size(f.Received)}  ·  ↑ {Usage.Size(f.Sent)}");
            AddPropertyRow("Last seen",f.When);
        }
        else if(snap.Kind==ActivityNodeKind.Process)
        {
            PropertiesHeading.Text="Process Properties";
            AddPropertyRow("Process",$"PID {snap.Pid} · {(snap.IsProcessAlive?"Running":"Ended")}");
            AddPropertyRow("Application",snap.AppPath);
            AddPropertyRow("Connections",$"{snap.ConnectionCount:N0} observed");
            AddPropertyRow("Network",snap.NetworkLabel);
            AddPropertyRow("Countries",snap.CountryDetail);
            AddPropertyRow("Transfer",$"↓ {Usage.Size(snap.ReceivedBytes)}  ·  ↑ {Usage.Size(snap.SentBytes)}");
            AddPropertyRow("Last seen",snap.LastSeen.ToLocalTime().ToString("MMM d HH:mm:ss"));
        }
        else
        {
            PropertiesHeading.Text="Application Properties";
            AddPropertyRow("Executable",snap.AppPath);
            AddPropertyRow("Processes",$"{snap.ProcessCount:N0} observed ({snap.AliveProcessCount} running, {snap.ProcessCount-snap.AliveProcessCount} ended)");
            AddPropertyRow("Connections",$"{snap.ConnectionCount:N0} observed");
            AddPropertyRow("Network",snap.NetworkLabel);
            AddPropertyRow("Countries",snap.CountryDetail);
            AddPropertyRow("Transfer",$"↓ {Usage.Size(snap.ReceivedBytes)}  ·  ↑ {Usage.Size(snap.SentBytes)}");
        }
    }

    void RenderRules(ActivityNodeSnapshot snap)
    {
        syncingInspector=true;
        try
        {
            var r=snap.Rules;
            RulesScopeText.Text=r.ScopeLabel;
            RulesDirectText.Text=r.DirectSummary;
            RulesEffectiveText.Text=r.EffectiveSummary;
            RulesStatusText.Text=r.StateLabel;

            // Inheritance banner + Go to rule
            if(!string.IsNullOrEmpty(r.InheritanceNotice))
            {
                InheritanceText.Text=r.InheritanceNotice;
                GoToRuleButton.Visibility=r.GoToNodeKey!=null || r.GoToRuleKey!=null?Visibility.Visible:Visibility.Collapsed;
                InheritanceBanner.Visibility=Visibility.Visible;
            }
            else InheritanceBanner.Visibility=Visibility.Collapsed;

            // Conflicts / caveats banner
            ConflictsList.Children.Clear();
            if(r.Conflicts.Count>0)
            {
                foreach(var c in r.Conflicts)
                {
                    var tb=new TextBlock{Text="• "+c,FontSize=11.5,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,2)};
                    tb.SetResourceReference(TextBlock.ForegroundProperty,"WarnInk");
                    ConflictsList.Children.Add(tb);
                }
                ConflictsBanner.Visibility=Visibility.Visible;
            }
            else ConflictsBanner.Visibility=Visibility.Collapsed;

            // Unsupported explanation
            if(!string.IsNullOrEmpty(r.UnsupportedReason))
            {
                UnsupportedText.Text=r.UnsupportedReason;
                UnsupportedBanner.Visibility=Visibility.Visible;
            }
            else UnsupportedBanner.Visibility=Visibility.Collapsed;

            // Group 1: Block (In / Out)
            RuleBlockInCheck.IsEnabled=r.CanEditDirect;
            RuleBlockOutCheck.IsEnabled=r.CanEditDirect;
            RuleBlockInCheck.IsChecked=r.DirectCapBlockIn;
            RuleBlockOutCheck.IsChecked=r.DirectCapBlockOut;

            bool fwAvail=IsFirewallAvailable?.Invoke()==true;
            if(snap.Kind==ActivityNodeKind.App && r.CanEditDirect)
            {
                FirewallBlockRow.Visibility=Visibility.Visible;
                bool fwBlocked=r.FirewallBlockMask!=0;
                FirewallBlockStatus.Text=fwBlocked
                    ?"Windows Firewall: Permanently blocked ("+(r.FirewallBlockMask==3?"In/Out":r.FirewallBlockMask==2?"In":"Out")+")"
                    :"Windows Firewall: Not permanently blocked";
                FirewallBlockBtn.Content=fwBlocked?"Unblock Firewall":"Block Firewall";
                FirewallBlockBtn.IsEnabled=fwAvail;
            }
            else if(snap.Kind==ActivityNodeKind.Connection && r.MatchingEndpointBlocks.Count>0)
            {
                FirewallBlockRow.Visibility=Visibility.Visible;
                FirewallBlockStatus.Text=$"Windows Firewall endpoint block matches this destination ({r.MatchingEndpointBlocks.Count}).";
                FirewallBlockBtn.Visibility=Visibility.Collapsed;
            }
            else
            {
                FirewallBlockRow.Visibility=Visibility.Collapsed;
                FirewallBlockBtn.Visibility=Visibility.Visible;
            }

            if(r.MatchingAccessRules.Count>0)
            {
                AccessRulesNote.Text="Scoped Access rules: "+string.Join(" · ",r.MatchingAccessRules.Select(a=>$"{a.Target} {a.ScopeName} {a.Action}"));
                AccessRulesNote.Visibility=Visibility.Visible;
            }
            else AccessRulesNote.Visibility=Visibility.Collapsed;

            // Group 2: Limit (In / Out)
            RuleLimitEditBtn.IsEnabled=r.CanEditDirect;
            var direct=r.DirectCap;
            bool hasDirectLimit=direct!=null && (direct.Download>0 || direct.Upload>0);
            RuleLimitPauseBtn.Visibility=direct!=null?Visibility.Visible:Visibility.Collapsed;
            RuleLimitPauseBtn.Content=direct?.Enabled==false?"Resume":"Pause";
            RuleLimitClearBtn.Visibility=hasDirectLimit?Visibility.Visible:Visibility.Collapsed;
            RuleLimitDetail.Text=hasDirectLimit
                ?$"Direct: ↓ {direct!.Describe(false)} · ↑ {direct.Describe(true)} ({(direct.Enabled?"Active":"Paused")})"
                :(r.EffectiveLimitInKiB>0 || r.EffectiveLimitOutKiB>0
                    ?$"Direct: None · Effective: ↓ {Cap.Format(r.EffectiveLimitInKiB)} · ↑ {Cap.Format(r.EffectiveLimitOutKiB)}"
                    :"No speed limit configured (Unlimited).");

            // Group 3: Priority
            RulePriorityBox.IsEnabled=r.CanEditDirect;
            int pIdx=r.DirectWeight switch { 1=>1, 2=>2, 4=>3, _=>0 };
            RulePriorityBox.SelectedIndex=pIdx;
            RulePriorityNote.Text=r.PriorityNeedsPcLimit
                ?"Waiting: Priority shares only apply when an active, unfiltered This PC speed limit is configured in Traffic Rules."
                :r.DirectWeight>0?"Shares bandwidth under the active This PC limit."
                :r.EffectiveWeight>0?$"Inherited priority weight ({r.EffectiveWeight}×) from parent rule."
                :"Optional bandwidth share weight under a This PC limit.";

            // Group 4: Quota
            RuleQuotaBox.IsEnabled=r.CanEditDirect;
            RuleQuotaPeriodBox.IsEnabled=r.CanEditDirect;
            RuleQuotaSaveBtn.IsEnabled=r.CanEditDirect;
            if(!RuleQuotaBox.IsKeyboardFocused)
                RuleQuotaBox.Text=r.DirectQuotaMiB.ToString(CultureInfo.InvariantCulture);
            RuleQuotaPeriodBox.SelectedItem=r.DirectQuotaPeriod is "Day" or "Week" or "Month"?r.DirectQuotaPeriod:"Month";
            if(r.DirectQuotaMiB>0)
            {
                double pct=Math.Clamp(100d*r.DirectQuotaUsedBytes/(r.DirectQuotaMiB*1048576d),0d,100d);
                RuleQuotaBar.Value=double.IsFinite(pct)?pct:0;
                RuleQuotaBar.Visibility=Visibility.Visible;
                RuleQuotaResetBtn.Visibility=Visibility.Visible;
                RuleQuotaNote.Text=$"{Usage.Size(r.DirectQuotaUsedBytes)} of {r.DirectQuotaMiB:N0} MiB ({r.DirectQuotaPeriod}) used — rule triggers after quota.";
            }
            else
            {
                RuleQuotaBar.Visibility=Visibility.Collapsed;
                RuleQuotaResetBtn.Visibility=Visibility.Collapsed;
                RuleQuotaNote.Text="0 MiB applies rules immediately. Set a MiB threshold to trigger limit/block after that transfer.";
            }
        }
        finally
        {
            syncingInspector=false;
        }
    }

    // --- Inspector Quick Rule Actions (one source of truth shared with Traffic Rules) ---

    void QuickBlockToggleClick(object sender,RoutedEventArgs e)
    {
        if(syncingInspector || SelectedRow is not { } row || !row.Snapshot.Rules.CanEditDirect) return;
        var snap=row.Snapshot;
        try
        {
            var updated=ActivityRuleEditor.BuildCapUpdate(
                snap.Kind,snap.AppPath,snap.Flow,snap.Rules.DirectCap,
                blockDownload:RuleBlockInCheck.IsChecked==true,
                blockUpload:RuleBlockOutCheck.IsChecked==true);
            if(!updated.HasRule)
            {
                if(snap.Rules.DirectCap is { } existing) RemoveCap?.Invoke(existing.RuleKey);
                ActivityNotice.Show($"Cleared transfer block for {snap.Rules.ScopeLabel}.",warning:false);
            }
            else
            {
                SaveCap?.Invoke(updated);
                ActivityNotice.Show($"Updated block for {snap.Rules.ScopeLabel}.",warning:false);
            }
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void FirewallBlockToggleClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow is not { } row || row.Snapshot.Kind!=ActivityNodeKind.App) return;
        bool shouldBlock=row.Snapshot.Rules.FirewallBlockMask==0;
        ToggleFirewallBlock?.Invoke(row.Snapshot.AppPath,shouldBlock);
    }

    void RuleLimitEditClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow is { } row) OpenInlineEditor(row.Snapshot,focusBlock:false);
    }

    void RuleLimitPauseClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow?.Snapshot.Rules.DirectCap is not { } cap) return;
        try
        {
            SetCapEnabled?.Invoke(cap.RuleKey,!cap.Enabled);
            ActivityNotice.Show($"{(!cap.Enabled?"Resumed":"Paused")} rule for {SelectedRow.Snapshot.Rules.ScopeLabel}.",warning:false);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void RuleLimitClearClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow is not { } row || row.Snapshot.Rules.DirectCap is not { } cap) return;
        try
        {
            var updated=ActivityRuleEditor.BuildCapUpdate(
                row.Snapshot.Kind,row.Snapshot.AppPath,row.Snapshot.Flow,cap,
                downloadKiB:0,uploadKiB:0);
            if(!updated.HasRule) RemoveCap?.Invoke(cap.RuleKey);
            else SaveCap?.Invoke(updated);
            ActivityNotice.Show($"Cleared speed limits for {row.Snapshot.Rules.ScopeLabel}.",warning:false);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void RulePriorityChanged(object sender,SelectionChangedEventArgs e)
    {
        if(syncingInspector || SelectedRow is not { } row || !row.Snapshot.Rules.CanEditDirect || RulePriorityBox.SelectedIndex<0) return;
        int weight=new[]{0,1,2,4}[Math.Clamp(RulePriorityBox.SelectedIndex,0,3)];
        if(weight==row.Snapshot.Rules.DirectWeight) return;
        try
        {
            var updated=ActivityRuleEditor.BuildCapUpdate(
                row.Snapshot.Kind,row.Snapshot.AppPath,row.Snapshot.Flow,row.Snapshot.Rules.DirectCap,
                weight:weight);
            if(!updated.HasRule)
            {
                if(row.Snapshot.Rules.DirectCap is { } existing) RemoveCap?.Invoke(existing.RuleKey);
            }
            else SaveCap?.Invoke(updated);
            ActivityNotice.Show($"Updated priority for {row.Snapshot.Rules.ScopeLabel}.",warning:false);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void RuleQuotaSaveClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow is not { } row || !row.Snapshot.Rules.CanEditDirect) return;
        if(!int.TryParse(RuleQuotaBox.Text.Trim(),out int quota) || quota<0)
        {
            ActivityNotice.Show("Enter a non-negative whole number for quota (MiB).");
            return;
        }
        string period=RuleQuotaPeriodBox.SelectedItem as string ?? "Month";
        var existing=row.Snapshot.Rules.DirectCap;
        if(quota>0 && (existing==null || !existing.HasRule))
        {
            ActivityNotice.Show("Set a Block, Limit, or Priority first — quota triggers a rule once reached.");
            return;
        }
        try
        {
            var updated=ActivityRuleEditor.BuildCapUpdate(
                row.Snapshot.Kind,row.Snapshot.AppPath,row.Snapshot.Flow,existing,
                quotaMiB:quota,quotaPeriod:period);
            if(updated.HasRule) SaveCap?.Invoke(updated);
            ActivityNotice.Show(quota>0
                ?$"Quota set to {quota:N0} MiB ({period}) for {row.Snapshot.Rules.ScopeLabel}."
                :$"Quota cleared for {row.Snapshot.Rules.ScopeLabel}.",warning:false);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void RuleQuotaResetClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow?.Snapshot.Rules.DirectCap is not { } cap) return;
        try
        {
            ResetCapQuota?.Invoke(cap.RuleKey);
            ActivityNotice.Show($"Reset quota counter for {SelectedRow.Snapshot.Rules.ScopeLabel}.",warning:false);
        }
        catch(Exception ex) { ActivityNotice.Show(ex.Message); }
    }

    void GoToInheritedRuleClick(object sender,RoutedEventArgs e)
    {
        var snap=inlineTarget??SelectedRow?.Snapshot;
        if(snap==null) return;
        if(snap.Rules.GoToNodeKey is { } nodeKey)
        {
            var target=Rows.FirstOrDefault(r=>r.Key==nodeKey);
            if(target!=null)
            {
                CloseInlineEditor(restoreFocus:false);
                SelectRowAndFocus(target);
                return;
            }
        }
        if(snap.Rules.GoToRuleKey is { } ruleKey)
            OpenInTrafficRules?.Invoke(snap.AppPath,ruleKey);
    }

    void OpenTrafficRulesClick(object sender,RoutedEventArgs e)
    {
        if(SelectedRow is not { } row) return;
        var snap=row.Snapshot;
        OpenInTrafficRules?.Invoke(snap.AppPath,snap.Rules.DirectCap?.RuleKey??snap.Rules.GoToRuleKey);
    }

    // --- Inspector splitter ---

    void InspectorGripDelta(object sender,DragDeltaEventArgs e)
    {
        double next=Math.Clamp(InspectorCol.ActualWidth-e.HorizontalChange,InspectorCol.MinWidth,InspectorCol.MaxWidth);
        InspectorCol.Width=new GridLength(next);
    }

    void InspectorGripReset(object sender,MouseButtonEventArgs e)=>InspectorCol.Width=new GridLength(372);

    void InspectorGripKeyDown(object sender,KeyEventArgs e)
    {
        if(e.Key is Key.Left or Key.Right)
        {
            double delta=e.Key==Key.Left?16:-16;
            InspectorCol.Width=new GridLength(Math.Clamp(InspectorCol.ActualWidth+delta,InspectorCol.MinWidth,InspectorCol.MaxWidth));
            e.Handled=true;
        }
    }
}
