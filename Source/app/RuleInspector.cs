using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;

namespace NetworkLedger;

partial class Dashboard
{
    sealed partial class AppRow
    {
        AccessRule[]? Saved;
        public int LimitCount;
        public string FirewallLabel=>Available?Item.State:"Unknown";
        public string QuickLabel=>Blocked?Item.State:Saved switch
        {
            [var r]=>r.ScopeName+" "+(r.Block?"×":"✓"),
            {Length:>1}=>Saved.Length+" rules",
            _=>Limit!=null && !Directional?"Limited":State
        };
        public Brush QuickInk=>Blocked || Saved?.Any(r=>r.Block)==true?Appearance.Brush("BadInk"):
            Saved!=null?Appearance.Brush("Green"):StateInk;
        public string QuickTip=>string.Join("\n",Saved?.Select(r=>$"{r.Target} · {r.ScopeName} · {r.Action}"+(r.ScheduleText!=""?$" ({r.ScheduleText})":"")+$"\n{r.Times.Display}")??[])
            +(Saved!=null?"\n":"")+StateTip+"\nChoose access rules";
        public string LimitLabel=>LimitCount>1?LimitCount+" rules":Limit==null?"Add…":
            (!Limit.Enabled?"Paused · ":"")+"↓ "+Limit.Describe(false)+" ↑ "+Limit.Describe(true);
        public string Networks=>string.Join(", ",Saved?.Where(r=>r.Network!="").Select(r=>r.Target).Distinct()??[]);
        AccessRule? Global(AccessScope scope)=>Saved?.FirstOrDefault(r=>r.Network=="" && r.Scope==scope);
        string Label(AccessScope scope)=>Global(scope)?.Action??(Saved?.Any(r=>r.Scope==scope)==true?"Scoped":"—");
        Brush Ink(AccessScope scope)=>Appearance.Brush(Global(scope)?.Block switch {true=>"BadInk",false=>"Green",_=>"Muted"});
        public string All=>Label(AccessScope.All);
        public string Lan=>Label(AccessScope.Lan);
        public string Internet=>Label(AccessScope.Internet);
        public string Local=>Label(AccessScope.Local);
        public Brush AllInk=>Ink(AccessScope.All);
        public Brush LanInk=>Ink(AccessScope.Lan);
        public Brush InternetInk=>Ink(AccessScope.Internet);
        public Brush LocalInk=>Ink(AccessScope.Local);
    }

    bool updatingRows,loadingTargets,inspectorReady;
    string? inspecting;
    string quickRuleId="";
    int quickLastUnit;
    Cap? quickEditingCap;
    CheckBox[] accessDayBoxes=[];
    (object? Access,object? Firewall,object? Limits,bool Available) renderedRules;
    static readonly NetworkChoice[] categories=[new("","All networks"),new("Private","Private"),new("Public","Public"),new("Domain","Domain")];
    NetworkChoice Target=>AccessNetwork.SelectedItem as NetworkChoice??categories[0];

    static readonly string[] schedulePresets=[
        "Always",
        "Work hours (09:00–17:00 Mon–Fri)",
        "Outside work hours",
        "Night (22:00–06:00)",
        "Weekends",
        "For 1 hour",
        "For 4 hours",
        "Custom…"
    ];

    void EnsureInspectorControls()
    {
        if(inspectorReady) return;
        inspectorReady=true;
        AccessSchedulePreset.ItemsSource=schedulePresets;
        AccessSchedulePreset.SelectedIndex=0;
        string[] days=["M","T","W","T","F","S","S"];
        accessDayBoxes=days.Select(d=>
        {
            var box=new CheckBox{Content=d,IsChecked=true,FontSize=11,Margin=new Thickness(0,0,6,0)};
            AccessScheduleDays.Children.Add(box);
            return box;
        }).ToArray();
        QuickCapUnit.ItemsSource=new[]{"KiB/s","MiB/s","Mbps"};
        QuickCapUnit.SelectedIndex=0;
        QuickQuotaPeriod.ItemsSource=new[]{"Month","Week","Day"};
        QuickQuotaPeriod.SelectedIndex=0;
        QuickCapSchedule.ItemsSource=schedulePresets[..^1];
        QuickCapSchedule.SelectedIndex=0;
    }

    static RuleSchedule? ScheduleFromPreset(int index,DateTimeOffset now) => index switch
    {
        1=>RuleSchedule.WorkHours,
        2=>RuleSchedule.OutsideWorkHours,
        3=>RuleSchedule.Night,
        4=>RuleSchedule.Weekends,
        5=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(1)),
        6=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(4)),
        _=>null
    };

    void AccessSchedulePresetChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!inspectorReady) return;
        AccessScheduleCustom.Visibility=ShowIf(AccessSchedulePreset.SelectedIndex==7);
    }

    RuleSchedule? ReadAccessSchedule()
    {
        EnsureInspectorControls();
        int idx=AccessSchedulePreset.SelectedIndex;
        if(idx<=0) return null;
        if(idx<7) return ScheduleFromPreset(idx,DateTimeOffset.Now);
        if(!TimeOnly.TryParseExact(AccessStartBox.Text,"HH:mm",out var start) ||
            !TimeOnly.TryParseExact(AccessEndBox.Text,"HH:mm",out var end))
            throw new FormatException("Use 24-hour times (HH:mm) for the access schedule.");
        int mask=0;
        for(int i=0;i<accessDayBoxes.Length && i<7;i++) if(accessDayBoxes[i].IsChecked==true) mask|=1<<i;
        if(mask==0) throw new FormatException("Select at least one day for the access schedule.");
        int sm=start.Hour*60+start.Minute,em=end.Hour*60+end.Minute;
        var s=new RuleSchedule(sm==em?[]:[new(sm,em)],mask,AccessOutsideCheck.IsChecked==true);
        return s.IsAlways?null:s;
    }

    void UpdateRuleApps()
    {
        if(renderedRules==(access,blocked,bandwidth.Limits,Available)) return;
        renderedRules=(access,blocked,bandwidth.Limits,Available);
        var limits=bandwidth.Limits.Where(c=>!c.Group).ToLookup(c=>c.Path,StringComparer.OrdinalIgnoreCase);
        var list=blocked.Keys.Concat(accessIndex.Keys).Concat(limits.Select(g=>g.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(path=>
            {
                var entry=new Entry(path,default,default,blocked.GetValueOrDefault(path));
                var row=new AppRow(this,entry){LimitCount=limits[path].Count()};
                row.Update(entry,0,Available,true,limits[path].FirstOrDefault());
                return row;
            }).OrderBy(r=>r.Name,StringComparer.CurrentCultureIgnoreCase).ToArray();
        updatingRows=true;
        try
        {
            RuleApps.ItemsSource=list;
            RuleApps.SelectedItem=list.FirstOrDefault(r=>Same(r.Key,inspecting));
        }
        finally { updatingRows=false; }
        RuleCount.Text=$"Application rules  ·  {list.Length}";
        NoRuleApps.Visibility=ShowIf(list.Length==0);
        RefreshInspector();
    }
    static bool Same(string a,string? b)=>string.Equals(a,b,StringComparison.OrdinalIgnoreCase);
    void InspectSelection(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || updatingRows || sender!=e.OriginalSource) return;
        if(((DataGrid)sender).SelectedItem is AppRow row) InspectApp(row.Key);
        else HideInspector();
    }
    void InspectApp(string path)
    {
        if(!Usage.LooksLikeExe(path)){HideInspector();return;}
        EnsureInspectorControls();
        if(!Same(path,inspecting))
        {
            inspecting=path;
            AccessNetwork.SelectedIndex=0;
            SetTargets([]);
            InspectCapForm.Visibility=Visibility.Collapsed;
        }
        Inspector.Visibility=Visibility.Visible;
        RefreshInspector();
    }
    void HideInspector()
    {
        inspecting=null;
        InspectCapForm.Visibility=Visibility.Collapsed;
        Inspector.Visibility=Visibility.Collapsed;
    }
    void CloseInspector(object sender,RoutedEventArgs e)
    {
        HideInspector();
        Programs.SelectedItem=RuleApps.SelectedItem=null;
    }
    void PickAccess(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Windows programs (*.exe)|*.exe",CheckFileExists=true};
        if(dialog.ShowDialog(this)==true)
        {
            RuleApps.SelectedItem=null;
            CapEditor.Visibility=Visibility.Collapsed;
            InspectApp(dialog.FileName);
            SpeedPage.ScrollToTop();
        }
    }
    void SetTargets(List<NetworkProfileInfo> active)
    {
        loadingTargets=true;
        string id=AccessNetwork.ItemsSource==null?"":Target.Id;
        var choices=categories.Concat(active.Select(n=>new NetworkChoice(n.Id.ToString("N"),n.Name)))
            .Concat(access.Select(r=>new NetworkChoice(r.Network,r.Target))).DistinctBy(n=>n.Id).ToList();
        AccessNetwork.ItemsSource=choices;
        AccessNetwork.SelectedItem=choices.FirstOrDefault(n=>n.Id==id)??choices[0];
        loadingTargets=false;
    }
    async void LoadTargets(object sender,EventArgs e)
    {
        try
        {
            var networks=await Task.Run(()=>NetworkProfiles.ReadDetailed());
            if(!closed && inspecting!=null){SetTargets(networks);RefreshInspector();}
        }
        catch(Exception ex){ShowError(ex.Message);}
    }
    void TargetChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!loadingTargets) RefreshInspector();
    }
    void SetAccess(AccessRule slot,bool? block)
    {
        if(applying){Feedback.Show("Please wait for the current rule change.",false);return;}
        if(limitedMode || invalidAccess){ShowError(accessError??"Restart as administrator to change access rules.");return;}
        var next=access.Where(r=>!r.SameSlot(slot)).ToList();
        if(block.HasValue) next.Add(slot.Change(block.Value,access.FirstOrDefault(slot.SameSlot),DateTimeOffset.UtcNow));
        ApplyAccess(next.ToArray(),true);
    }
    void QuickAccess(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {DataContext:AppRow row} button) return;
        var path=row.Key;
        var menu=new ContextMenu{PlacementTarget=button,Placement=PlacementMode.Bottom};
        bool single=Enum.TryParse<AccessScope>(button.Tag as string,out var selected);
        foreach(var scope in Enum.GetValues<AccessScope>())
        {
            if(single && scope!=selected) continue;
            var slot=new AccessRule(path,scope,false);
            var current=access.FirstOrDefault(slot.SameSlot);
            var group=new MenuItem{Header=slot.ScopeName+"  ·  "+(current?.Action??"Default"),IsEnabled=row.CanLimit};
            if(!single) menu.Items.Add(group);
            var items=single?menu.Items:group.Items;
            foreach(bool? action in new bool?[]{true,false,null})
            {
                var item=new MenuItem{Header=(action switch {true=>"Block",false=>"Allow",_=>"Reset"})+
                    (single?" "+slot.ScopeName:""),IsChecked=current?.Block==action,IsEnabled=row.CanLimit && current?.Block!=action};
                item.Click+=(_,_)=>SetAccess(slot,action);
                items.Add(item);
            }
        }
        menu.Items.Add(new Separator());
        MenuAction(menu,"Network and profile options…",row.CanLimit,()=>InspectApp(path));
        MenuAction(menu,"Speed and transfer limits…",row.CanLimit,()=>
        {
            InspectApp(path);
            var existing=bandwidth.Limits.FirstOrDefault(c=>Same(c.Path,path));
            OpenQuickCapForm(path,existing);
        });
        menu.IsOpen=true;
    }
    void InspectBlock(object sender,RoutedEventArgs e)
    {
        if(inspecting is {} path) ApplyBlock(path,!blocked.ContainsKey(path));
        RefreshInspector();
    }
    void InspectCap(object sender,RoutedEventArgs e)
    {
        if(inspecting is not {} path) return;
        if(InspectCapForm.Visibility==Visibility.Visible && quickEditingCap==null)
        {
            InspectCapForm.Visibility=Visibility.Collapsed;
            return;
        }
        OpenQuickCapForm(path,null);
    }

    void OpenQuickCapForm(string path,Cap? existing)
    {
        EnsureInspectorControls();
        quickEditingCap=existing;
        bool hasAnyForApp=bandwidth.Limits.Any(c=>Same(c.Path,path));
        quickRuleId=existing!=null?(existing.Id??""):(hasAnyForApp?Guid.NewGuid().ToString("N")[..8]:"");
        QuickCapTitle.Text=existing!=null?"Edit limit":"Add speed / transfer limit";
        quickLastUnit=0;
        QuickCapUnit.SelectedIndex=0;
        QuickDownLabel.Text="Download (KiB/s)";
        QuickUpLabel.Text="Upload (KiB/s)";
        QuickDownBox.Text=(existing?.Download??0).ToString();
        QuickUpBox.Text=(existing?.Upload??0).ToString();
        QuickBlockDown.IsChecked=existing?.BlockDownload==true;
        QuickBlockUp.IsChecked=existing?.BlockUpload==true;
        QuickDownBox.IsEnabled=QuickBlockDown.IsChecked!=true;
        QuickUpBox.IsEnabled=QuickBlockUp.IsChecked!=true;
        QuickQuotaBox.Text=(existing?.QuotaMiB??0).ToString();
        QuickQuotaPeriod.SelectedItem=existing?.QuotaPeriod is "Day" or "Week" or "Month"?existing.QuotaPeriod:"Month";
        QuickCapSchedule.SelectedIndex=0;
        InspectCapForm.Visibility=Visibility.Visible;
        if(QuickDownBox.IsEnabled){QuickDownBox.Focus();QuickDownBox.SelectAll();}
    }

    void QuickCapUnitChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!inspectorReady || QuickCapUnit.SelectedIndex<0 || QuickCapUnit.SelectedIndex==quickLastUnit || QuickCapUnit.SelectedItem is not string unitLabel) return;
        int next=QuickCapUnit.SelectedIndex;
        QuickDownLabel.Text=$"Download ({unitLabel})";
        QuickUpLabel.Text=$"Upload ({unitLabel})";
        if(double.TryParse(QuickDownBox.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out var d))
            QuickDownBox.Text=FromKiB(ToKiB(d,quickLastUnit),next).ToString(System.Globalization.CultureInfo.CurrentCulture);
        if(double.TryParse(QuickUpBox.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out var u))
            QuickUpBox.Text=FromKiB(ToKiB(u,quickLastUnit),next).ToString(System.Globalization.CultureInfo.CurrentCulture);
        quickLastUnit=next;
    }

    void QuickDirectionChanged(object sender,RoutedEventArgs e)
    {
        var box=sender==QuickBlockDown?QuickDownBox:QuickUpBox;
        box.IsEnabled=((CheckBox)sender).IsChecked!=true;
        if(!box.IsEnabled && (!double.TryParse(box.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out var v) || v<0))
            box.Text="0";
    }

    void CancelQuickCapClick(object sender,RoutedEventArgs e)
    {
        InspectCapForm.Visibility=Visibility.Collapsed;
        quickEditingCap=null;
    }

    void QuickCapAdvancedClick(object sender,RoutedEventArgs e)
    {
        if(inspecting is not {} path) return;
        string? ruleKey=quickEditingCap?.RuleKey;
        InspectCapForm.Visibility=Visibility.Collapsed;
        ShowCapEditor(path,ruleKey);
    }

    void SaveQuickCapClick(object sender,RoutedEventArgs e)
    {
        if(inspecting is not {} path) return;
        if(!double.TryParse(QuickDownBox.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out var downVal) ||
            !double.TryParse(QuickUpBox.Text,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.CurrentCulture,out var upVal))
        {ShowError("Enter valid non-negative numbers for download and upload limits.");return;}
        int unit=Math.Max(0,QuickCapUnit.SelectedIndex);
        int down=ToKiB(downVal,unit),up=ToKiB(upVal,unit);
        if(down is <0 or >1000000 || up is <0 or >1000000)
        {ShowError("Converted limits must be between 0 and 1,000,000 KiB/s.");return;}
        if(!int.TryParse(QuickQuotaBox.Text,out var quota) || quota<0)
        {ShowError("Enter a non-negative whole number for quota (MiB).");return;}
        string period=QuickQuotaPeriod.SelectedItem as string ?? "Month";
        var sched=QuickCapSchedule.SelectedIndex>0
            ? ScheduleFromPreset(QuickCapSchedule.SelectedIndex,DateTimeOffset.Now)
            : quickEditingCap?.Schedule;
        int startMin=sched?.Windows.Length>0?sched.Windows[0].StartMinute:(quickEditingCap?.StartMinute??0);
        int endMin=sched?.Windows.Length>0?sched.Windows[0].EndMinute:(quickEditingCap?.EndMinute??0);
        int daysMask=sched?.DaysMask??(quickEditingCap?.DaysMask??127);
        var rule=new Cap(path,down,up,QuickBlockDown.IsChecked==true,QuickBlockUp.IsChecked==true,
            startMin,endMin,quota,quickEditingCap?.Address??"",quickEditingCap?.RemotePort??0,
            quickEditingCap?.LocalPort??0,quickEditingCap?.Protocol??"Any",quickEditingCap?.Weight??0,
            quickRuleId,quickEditingCap?.Enabled??true,daysMask,period,quickEditingCap?.NetworkId??"")
            { Schedule=sched };
        if(!rule.ConditionsValid){ShowError("Check the speed limit and quota values.");return;}
        Try(()=>
        {
            bandwidth.Save(rule);
            InspectCapForm.Visibility=Visibility.Collapsed;
            quickEditingCap=null;
            Refresh();
            RefreshInspector();
        });
    }

    Button SmallAction(string label,Action action)
    {
        var button=new Button{Content=label,Padding=new Thickness(6,4,6,4),Margin=new Thickness(2),FontSize=12};
        button.Click+=(_,_)=>action();
        return button;
    }
    static TextBlock DateLabel(RuleTimes times)
    {
        var text=new TextBlock{Text=times.Display,FontSize=12,Margin=new Thickness(3,2,0,6),TextWrapping=TextWrapping.Wrap};
        text.SetResourceReference(ForegroundProperty,"Muted");
        return text;
    }
    void RefreshInspector()
    {
        if(inspecting is not {} path) return;
        EnsureInspectorControls();
        InspectName.Text=Usage.FileName(path);
        InspectPath.Text=path;
        bool editable=!Firewall.IsProtected(path);
        bool permanent=blocked.ContainsKey(path);
        InspectFirewall.Content=permanent?"Remove permanent block":"Block permanently";
        InspectFirewallDates.Visibility=ShowIf(permanent);
        InspectFirewallDates.Text=blocked.Times.GetValueOrDefault(path).Display;
        InspectFirewall.IsEnabled=Available && (permanent || editable);
        InspectAddCap.IsEnabled=editable;
        AccessButtons.Children.Clear();
        AccessButtons.IsEnabled=editable && !limitedMode && !invalidAccess;
        foreach(var scope in Enum.GetValues<AccessScope>())
        {
            var slot=new AccessRule(path,scope,false,Target.Id,Target.Label);
            var current=access.FirstOrDefault(slot.SameSlot);
            var line=new DockPanel();
            var buttons=new StackPanel{Orientation=Orientation.Horizontal};
            DockPanel.SetDock(buttons,Dock.Right);
            foreach(bool? action in new bool?[]{false,true,null})
            {
                var button=SmallAction(action switch {true=>"Block",false=>"Allow",_=>"Reset"},()=>
                {
                    if(!action.HasValue){SetAccess(slot,null);return;}
                    try
                    {
                        var sched=ReadAccessSchedule();
                        SetAccess(slot with {Schedule=sched},action);
                    }
                    catch(FormatException ex){ShowError(ex.Message);}
                });
                if(current!=null && current.Block==action)
                {
                    button.SetResourceReference(BackgroundProperty,action==true?"BadInk":"Green");
                    button.SetResourceReference(ForegroundProperty,"BaseFill");
                    button.FontWeight=FontWeights.SemiBold;
                }
                if(!action.HasValue) button.IsEnabled=current!=null;
                buttons.Children.Add(button);
            }
            line.Children.Add(buttons);
            line.Children.Add(new TextBlock{Text=scope==AccessScope.All?"All traffic":slot.ScopeName,VerticalAlignment=VerticalAlignment.Center});
            AccessButtons.Children.Add(line);
        }
        SavedAccess.Children.Clear();
        var now=DateTime.Now;
        foreach(var rule in accessIndex.GetValueOrDefault(path)??[])
        {
            bool active=applied.Any(p=>!p.Rule.FromAll && p.Rule.SameSlot(rule));
            string sched=rule.ScheduleText!=""?" · "+rule.ScheduleText:"";
            string state=!rule.IsActiveAt(now)?" (outside schedule)":active?"":" (inactive)";
            var label=$"{rule.Target} · {rule.ScopeName} · {rule.Action}{sched}{state}";
            var button=SmallAction(label,()=>AccessNetwork.SelectedItem=AccessNetwork.Items.Cast<NetworkChoice>().FirstOrDefault(n=>n.Id==rule.Network));
            button.Content=new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap};
            button.ToolTip=label;
            SavedAccess.Children.Add(button);
            SavedAccess.Children.Add(DateLabel(rule.Times));
        }
        InspectCaps.Children.Clear();
        foreach(var cap in bandwidth.Limits.Where(c=>Same(c.Path,path)))
        {
            InspectCaps.Children.Add(new TextBlock{Text=$"↓ {cap.Describe(false)}  ↑ {cap.Describe(true)}\n{cap.Conditions}",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,0)});
            InspectCaps.Children.Add(DateLabel(cap.Times));
            var line=new StackPanel{Orientation=Orientation.Horizontal};
            line.Children.Add(SmallAction(cap.Enabled?"Pause":"Resume",()=>Try(()=>{bandwidth.SetEnabled(cap.RuleKey,!cap.Enabled);Refresh();RefreshInspector();})));
            line.Children.Add(SmallAction("Edit",()=>OpenQuickCapForm(path,cap)));
            line.Children.Add(SmallAction("Remove",()=>Try(()=>{bandwidth.Remove(cap.RuleKey);Refresh();RefreshInspector();})));
            InspectCaps.Children.Add(line);
        }
    }
}
