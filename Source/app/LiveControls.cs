using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NetworkLedger;

partial class Dashboard
{
    Sample[]? frozen;
    DateTime frozenAt;
    (Scope Scope,int Index,bool Log,string Overlay)? shownChart;
    DateTime chartTime;
    string[] overlayKeys=[];
    internal static int LiveSpanSeconds(int index)=>index switch{1=>300,2=>900,3=>3600,4=>86400,_=>60};
    internal bool HandleSpace(bool repeat,ModifierKeys modifiers,IInputElement? focus)
    {
        if(!Home || !ChartPanel.IsVisible || modifiers!=ModifierKeys.None ||
            focus is TextBoxBase or PasswordBox or ComboBoxItem || RangeBox.IsDropDownOpen ||
            ScopeBox.IsDropDownOpen || ChartRange.IsDropDownOpen || OverlayBox.IsDropDownOpen ||
            AdapterFilter.IsDropDownOpen || DateStart.IsDropDownOpen || DateEnd.IsDropDownOpen)
            return false;
        if(!repeat) ToggleChart();
        return true;
    }
    void DashboardKeyDown(object sender,KeyEventArgs e)
    {
        if(arranging && e.Key==Key.Escape){arranging=false;ArrangeBoard();e.Handled=true;return;}
        if(Keyboard.Modifiers==ModifierKeys.Control && !e.IsRepeat)
        {
            if(e.Key==Key.B)
            {
                ApplySidebarState(!view.SidebarCollapsed,save:true,animate:true);
                e.Handled=true;return;
            }
            RadioButton[] pages=[HomeNav,ActivityNav,FlowNav,DevicesNav,ToolsNav,AppsNav,LimitsNav,HistoryNav,RulesNav,AlertNav,SettingsNav];
            if(e.Key>=Key.D1 && e.Key<=Key.D9)
            {
                pages[e.Key-Key.D1].IsChecked=true;
                e.Handled=true;return;
            }
            if(e.Key==Key.D0)
            {
                pages[9].IsChecked=true;
                e.Handled=true;return;
            }
            if(e.Key==Key.F)
            {
                if(ActivityNav.IsChecked==true)
                {
                    ActivityPaneView.ActivityQuery.Focus();ActivityPaneView.ActivityQuery.SelectAll();e.Handled=true;return;
                }
                if(DevicesNav.IsChecked==true && Devices.Query.IsVisible)
                {
                    Devices.Query.Focus();Devices.Query.SelectAll();e.Handled=true;return;
                }
                if(!Apps && !Rules && FlowNav.IsChecked!=true) FlowNav.IsChecked=true;
                var field=FlowNav.IsChecked==true?FlowQuery:Search;
                field.Focus();field.SelectAll();e.Handled=true;return;
            }
        }
        if(!arranging && e.Key==Key.Space) e.Handled=HandleSpace(e.IsRepeat,Keyboard.Modifiers,Keyboard.FocusedElement);
    }
    void FreezeClick(object sender,RoutedEventArgs e)=>ToggleChart();
    void ToggleChart()
    {
        if(frozen!=null){ResumeChart();ShowLive();return;}
        frozen=meter.SamplesFor(LiveSpanSeconds(liveIndex)).ToArray();
        frozenAt=lastTick;
        ChartTitle.Text="Chart paused";
        FreezeGlyph.Text="\uE768";
        FreezeButton.ToolTip="Resume live chart (Space)";
        Graph.Pause();
    }
    void ResumeChart()
    {
        frozen=null;
        shownChart=null;
        Graph.Stop();
        FreezeGlyph.Text="\uE769";
        FreezeButton.ToolTip="Freeze live chart (Space)";
        ChartTitle.Text="Live traffic";
    }
    void LogScaleChanged(object sender,RoutedEventArgs e)
    {
        if(!ready) return;
        view.LogScale=LogScaleCheck.IsChecked==true;
        Graph.LogScale=view.LogScale;
        shownChart=null;
        SaveView();
        if(History) Refresh(); else ShowLive();
    }
    void OverlayChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || OverlayBox.SelectedIndex<0) return;
        string? app=OverlayBox.SelectedIndex==0 || OverlayBox.SelectedIndex>overlayKeys.Length?null:overlayKeys[OverlayBox.SelectedIndex-1];
        meter.SetOverlayApp(app);
        shownChart=null;
        ShowLive();
    }
    void RefreshOverlayChoices()
    {
        if(OverlayBox.IsDropDownOpen || !Home) return;
        if(ticks%3!=0 && OverlayBox.Items.Count>0) return;
        var active=meter.ActivePaths.Where(Usage.LooksLikeExe).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p=>meter.Rate(p,Scope).Total).Take(15).ToArray();
        if(active.SequenceEqual(overlayKeys,StringComparer.OrdinalIgnoreCase) && OverlayBox.Items.Count>0) return;
        overlayKeys=active;
        var current=meter.OverlayApp;
        bool old=ready;
        ready=false;
        var items=new List<string>{"No overlay"};
        foreach(var p in active) items.Add(Usage.FileName(p));
        OverlayBox.ItemsSource=items;
        int idx=current==null?0:Array.FindIndex(active,p=>string.Equals(p,current,StringComparison.OrdinalIgnoreCase))+1;
        OverlayBox.SelectedIndex=idx>=0?idx:0;
        if(idx<0 && current!=null) meter.SetOverlayApp(null);
        ready=old;
    }
    void ShowLive()
    {
        RefreshOverlayChoices();
        var overlay=meter.OverlayApp??"";
        var selected=(Scope,liveIndex,view.LogScale,overlay);
        var time=frozen==null?lastTick:frozenAt;
        if(shownChart==selected && chartTime==time) return;
        var rate=(frozen==null?meter.Latest:frozen.LastOrDefault())?.Rate(Scope)??default;
        CurrentDown.Text=Usage.Rate(rate.Down);
        CurrentUp.Text=Usage.Rate(rate.Up);
        int span=LiveSpanSeconds(liveIndex);
        Graph.LogScale=view.LogScale;
        Graph.Live(frozen??meter.SamplesFor(span),Scope,span,time,frozen!=null,meter.OverlaySamples,meter.OverlayApp is { } ov?Usage.FileName(ov):null);
        shownChart=selected;
        chartTime=time;
    }
}
