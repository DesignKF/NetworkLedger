using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace NetworkLedger;

partial class Dashboard
{
    sealed record WidgetData(string Period,Traffic Total,List<Entry> Apps,Dictionary<string,Counters> Adapters,
        Counters All,string? Error=null);
    sealed record WidgetRow(string Key,string Name,string Amount,string Second="",string Third="",string Speed="");

    void UpdateWidgets()
    {
        if(widgets.Count==0 || closed || !ready) return;
        WidgetData data;
        try
        {
            var range=Range();
            var usage=ledger.WidgetUsage(range.From,range.To,!Docked(0));
            var apps=usage.Apps.Select(x=>new Entry(x.Key,Traffic.From(x.Value,Scope),meter.Rate(x.Key,Scope),0))
                .Where(x=>x.Bytes.Total>0).ToList();
            var all=usage.Apps.Values.Aggregate(default(Counters),(sum,c)=>sum.Add(c));
            string end=range.To==DateOnly.FromDateTime(DateTime.Today)?"now":range.To.ToString("dd MMM yyyy");
            string period=usage.Start==DateOnly.MinValue?"All recorded":$"{usage.Start:dd MMM yyyy} – {end}";
            data=new(period,Traffic.From(all,Scope),apps,usage.Adapters,all);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            historyError=ex.Message;
            data=new("",default,[],new(),default,ex.Message);
        }
        foreach(var widget in widgets.Values) widget.Update(data);
    }

    Action<WidgetData> BuildWidget(Window win,int index)
    {
        win.SetResourceReference(BackgroundProperty,"MainFill");
        win.SetResourceReference(ForegroundProperty,"Ink");
        var panel=new DockPanel{Margin=new Thickness(16)};
        win.Content=panel;
        void Top(FrameworkElement element){DockPanel.SetDock(element,Dock.Top);panel.Children.Add(element);}
        var header=new DockPanel();
        Top(header);
        var pin=new CheckBox{Content="On top",VerticalAlignment=VerticalAlignment.Center};
        pin.Click+=(_,_)=>win.Topmost=pin.IsChecked==true;
        DockPanel.SetDock(pin,Dock.Right);
        header.Children.Add(pin);
        var period=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=13,VerticalAlignment=VerticalAlignment.Center};
        period.SetResourceReference(ForegroundProperty,"Muted");
        header.Children.Add(period);
        var amount=new TextBlock{FontWeight=FontWeights.SemiBold,FontSize=index==4?20:29,Margin=new Thickness(0,6,0,10),TextWrapping=TextWrapping.Wrap};
        if(index is 1 or 2) amount.SetResourceReference(ForegroundProperty,index==1?"Download":"Upload");
        Top(amount);
        string ScopeName()=>(string)((Button)Scopes.Children[(int)Scope]).Content;
        if(index==4)
        {
            var graph=new TrafficChart{ClipToBounds=true};
            panel.Children.Add(graph);
            return _=>
            {
                int span=LiveSpanSeconds(liveIndex);
                var speed=meter.Latest?.Rate(Scope)??default;
                period.Text=$"{ScopeName()}  ·  {lastTick.AddSeconds(-span).ToLocalTime():HH:mm:ss} – {lastTick.ToLocalTime():HH:mm:ss}";
                amount.Text=$"↓ {Usage.Rate(speed.Down)}     ↑ {Usage.Rate(speed.Up)}";
                graph.LogScale=view.LogScale;
                graph.Live(meter.SamplesFor(span),Scope,span,lastTick,false,meter.OverlaySamples,meter.OverlayApp is {} ov?Usage.FileName(ov):null);
            };
        }
        var detail=new TextBlock{FontSize=13,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,12)};
        detail.SetResourceReference(ForegroundProperty,"Muted");
        Top(detail);
        var items=new ObservableCollection<WidgetRow>();
        var grid=new DataGrid{Style=(Style)FindResource(typeof(DataGrid)),ItemsSource=items,RowHeight=36,FontSize=13,
            CanUserSortColumns=false,CanUserReorderColumns=false,CanUserResizeColumns=true};
        foreach(var type in new[]{typeof(DataGridRow),typeof(DataGridColumnHeader),typeof(DataGridCell)})
            grid.Resources[type]=FindResource(type);
        void Column(string title,string property,bool name=false)
        {
            var style=new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
            if(name) style.Setters.Add(new Setter(ToolTipProperty,new Binding("Key")));
            else
            {
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty,TextAlignment.Right));
                style.Setters.Add(new Setter(MarginProperty,new Thickness(0,0,9,0)));
            }
            grid.Columns.Add(new DataGridTextColumn{Header=title,Binding=new Binding(property),ElementStyle=style,
                MinWidth=name?124:96,Width=name?new DataGridLength(1,DataGridLengthUnitType.Star):new DataGridLength(104)});
        }
        Column(index==0?"Adapter":"Application","Name",true);
        Column(index switch {1=>"Downloaded",2=>"Uploaded",_=>"Total"},"Amount");
        if(index is 0 or 3 or 5)
        {
            Column(index==0?"Internet":"Downloaded","Second");
            Column(index==0?"Local":"Uploaded","Third");
        }
        if(index==5) Column("Live rate","Speed");
        panel.Children.Add(new Border{Style=(Style)FindResource("Panel"),Padding=new Thickness(4),Child=grid});
        long Value(Traffic t)=>index switch {1=>t.Down,2=>t.Up,_=>t.Total};
        return data=>
        {
            period.Text=data.Error??$"{ScopeName()}  ·  {data.Period}";
            amount.Text=data.Error!=null?"—":index==3?$"{data.Apps.Count:N0} apps":Usage.Size(Value(data.Total));
            detail.Text="";
            List<WidgetRow> rows;
            if(index==0)
            {
                var known=data.Adapters.Values.Aggregate(default(Counters),(sum,c)=>sum.Add(c));
                var c=data.All;
                var missing=new Counters(c.ExternalUp-known.ExternalUp,c.ExternalDown-known.ExternalDown,
                    c.LocalUp-known.LocalUp,c.LocalDown-known.LocalDown);
                bool inconsistent=missing.ExternalUp<0 || missing.ExternalDown<0 || missing.LocalUp<0 || missing.LocalDown<0;
                if(inconsistent) detail.Text="Adapter records do not match the recorded total.";
                else if(Scope==Scope.All) detail.Text=$"Internet   {Usage.Size(Traffic.From(c,Scope.External).Total)}      Local   {Usage.Size(Traffic.From(c,Scope.Local).Total)}";
                rows=data.Adapters.Append(new("Unassigned",missing))
                    .Where(x=>!inconsistent && Traffic.From(x.Value,Scope).Total>0)
                    .OrderByDescending(x=>Traffic.From(x.Value,Scope).Total)
                    .Select(x=>new WidgetRow(x.Key,x.Key,Usage.Size(Traffic.From(x.Value,Scope).Total),
                        Scope==Scope.Local?"—":Usage.Size(Traffic.From(x.Value,Scope.External).Total),
                        Scope==Scope.External?"—":Usage.Size(Traffic.From(x.Value,Scope.Local).Total))).ToList();
            }
            else rows=data.Apps.Where(x=>Value(x.Bytes)>0).OrderByDescending(x=>Value(x.Bytes)).ThenBy(x=>x.Name)
                .Select(x=>new WidgetRow(x.Key,x.Name,Usage.Size(Value(x.Bytes)),Usage.Size(x.Bytes.Down),Usage.Size(x.Bytes.Up),
                    index==5?Usage.Rate(x.Rate.Total):"")).ToList();
            if(data.Error==null && Value(data.Total)==0) detail.Text="No usage recorded for this selection.";
            detail.Visibility=ShowIf(detail.Text.Length>0);
            // Preserve scroll position and avoid recreating the grid on each live tick.
            while(items.Count>rows.Count) items.RemoveAt(items.Count-1);
            for(int i=0;i<rows.Count;i++)
                if(i>=items.Count) items.Add(rows[i]);
                else if(items[i]!=rows[i]) items[i]=rows[i];
        };
    }
}
