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
        public string QuickTip=>string.Join("\n",Saved?.Select(r=>$"{r.Target} · {r.ScopeName} · {r.Action}\n{r.Times.Display}")??[])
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

    bool updatingRows,loadingTargets;
    string? inspecting;
    (object? Access,object? Firewall,object? Limits,bool Available) renderedRules;
    static readonly NetworkChoice[] categories=[new("","All networks"),new("Private","Private"),new("Public","Public"),new("Domain","Domain")];
    NetworkChoice Target=>AccessNetwork.SelectedItem as NetworkChoice??categories[0];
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
        if(!Same(path,inspecting))
        {
            inspecting=path;
            AccessNetwork.SelectedIndex=0;
            SetTargets([]);
        }
        Inspector.Visibility=Visibility.Visible;
        RefreshInspector();
    }
    void HideInspector()
    {
        inspecting=null;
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
        MenuAction(menu,"Speed and transfer limits…",row.CanLimit,()=>ShowCapEditor(path,bandwidth.Limits.FirstOrDefault(c=>Same(c.Path,path))?.RuleKey));
        menu.IsOpen=true;
    }
    void InspectBlock(object sender,RoutedEventArgs e)
    {
        if(inspecting is {} path) ApplyBlock(path,!blocked.ContainsKey(path));
        RefreshInspector();
    }
    void InspectCap(object sender,RoutedEventArgs e)
    {
        if(inspecting is {} path) ShowCap(path);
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
                var button=SmallAction(action switch {true=>"Block",false=>"Allow",_=>"Reset"},()=>SetAccess(slot,action));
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
        foreach(var rule in accessIndex.GetValueOrDefault(path)??[])
        {
            bool active=applied.Any(p=>!p.Rule.FromAll && p.Rule.SameSlot(rule));
            var label=$"{rule.Target} · {rule.ScopeName} · {rule.Action}"+(active?"":" (inactive)");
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
            line.Children.Add(SmallAction("Edit",()=>ShowCapEditor(path,cap.RuleKey)));
            InspectCaps.Children.Add(line);
        }
    }
}
