using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NetworkLedger;

partial class Dashboard
{
    Sample[]? frozen;
    DateTime frozenAt;
    (Scope Scope,int Index)? shownChart;
    DateTime chartTime;
    internal bool HandleSpace(bool repeat,ModifierKeys modifiers,IInputElement? focus)
    {
        if(!Home || !ChartPanel.IsVisible || modifiers!=ModifierKeys.None ||
            focus is TextBoxBase or PasswordBox or ComboBoxItem || RangeBox.IsDropDownOpen ||
            ScopeBox.IsDropDownOpen || ChartRange.IsDropDownOpen || DateStart.IsDropDownOpen || DateEnd.IsDropDownOpen)
            return false;
        if(!repeat) ToggleChart();
        return true;
    }
    void DashboardKeyDown(object sender,KeyEventArgs e)
    {
        if(Keyboard.Modifiers==ModifierKeys.Control && !e.IsRepeat)
        {
            if(e.Key>=Key.D1 && e.Key<=Key.D9)
            {
                RadioButton[] pages=[HomeNav,FlowNav,DevicesNav,AppsNav,LimitsNav,HistoryNav,RulesNav,AlertNav,SettingsNav];
                pages[e.Key-Key.D1].IsChecked=true;
                e.Handled=true;return;
            }
            if(e.Key==Key.F)
            {
                if(DevicesNav.IsChecked==true && Devices.Query.IsVisible)
                {
                    Devices.Query.Focus();Devices.Query.SelectAll();e.Handled=true;return;
                }
                if(!Apps && !Rules && FlowNav.IsChecked!=true) FlowNav.IsChecked=true;
                var field=FlowNav.IsChecked==true?FlowQuery:Search;
                field.Focus();field.SelectAll();e.Handled=true;return;
            }
        }
        if(e.Key==Key.Space) e.Handled=HandleSpace(e.IsRepeat,Keyboard.Modifiers,Keyboard.FocusedElement);
    }
    void FreezeClick(object sender,RoutedEventArgs e)=>ToggleChart();
    void ToggleChart()
    {
        if(frozen!=null){ResumeChart();ShowLive();return;}
        frozen=meter.Samples.ToArray();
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
    void ShowLive()
    {
        var selected=(Scope,liveIndex);
        var time=frozen==null?lastTick:frozenAt;
        if(shownChart==selected && chartTime==time) return;
        var rate=(frozen==null?meter.Latest:frozen.LastOrDefault())?.Rate(Scope)??default;
        CurrentDown.Text=Usage.Size(rate.Down)+"/s";
        CurrentUp.Text=Usage.Size(rate.Up)+"/s";
        Graph.Live(frozen??meter.Samples,Scope,liveIndex switch{1=>300,2=>900,_=>60},time,frozen!=null);
        shownChart=selected;
        chartTime=time;
    }
}
