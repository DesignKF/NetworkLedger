using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLedger;

static class LayoutWorkflow
{
    static void Check(bool ok,string name)
    {
        if(!ok) throw new Exception("FAIL "+name);
        Console.WriteLine("PASS "+name);
    }
    static void Paint(Window window,string name="")
    {
        window.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        if(name=="") return;
        var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
        bmp.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var file=File.Create(Path.Combine(AppContext.BaseDirectory,"layout-"+name+".png"));
        png.Save(file);
    }
    static void Place(Window window)
    {
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=window.Top=-15000;
        window.ShowActivated=window.ShowInTaskbar=false;
    }
    static void Drag(Thumb grip,int amount)=>grip.RaiseEvent(new DragDeltaEventArgs(amount,0){RoutedEvent=Thumb.DragDeltaEvent});
    static void CheckTrack(ScrollViewer viewer)
    {
        var bar=(ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar",viewer);
        var content=(ScrollContentPresenter)viewer.Template.FindName("PART_ScrollContentPresenter",viewer);
        Check(bar.IsVisible && content.TranslatePoint(new Point(content.ActualWidth,0),viewer).X+7<=
            bar.TranslatePoint(new Point(),viewer).X,"vertical track outside content");
    }
    public static void Run(Application app)
    {
        var dir=Directory.CreateTempSubdirectory("Ledger-layout-");
        var ledger=new Ledger(Path.Combine(dir.FullName,"History"));
        var today=DateOnly.FromDateTime(DateTime.Today);
        for(int i=0;i<24;i++)
        {
            string path=$@"C:\Samples\sample{i:00}.exe";
            ledger.Add(today,path,(24-i)*1048576,false,false,adapter:"Wi-Fi");
            ledger.Add(today,path,(i+1)*2048,true,true,adapter:"Ethernet");
        }
        ledger.Add(today,"Unattributed",9000,true,false);
        var w=new Dashboard(ledger){Width=1220,Height=790};
        Place(w);
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        void Invoke(string method,params object[] args)=>typeof(Dashboard).GetMethod(method,flags)!.Invoke(w,args);
        var view=(ViewPreferences)typeof(Dashboard).GetField("view",flags)!.GetValue(w)!;
        try
        {
            var policy=new SimulatedPolicy();
            var firewall=new Firewall(policy,()=>new System.Dynamic.ExpandoObject());
            string program=Path.Combine(dir.FullName,"fixture.exe");
            File.WriteAllText(program,"fixture");
            firewall.Block(program,3,7);
            var created=firewall.Read().Times[program];
            firewall.Block(program,3,7);
            Check(created.Created!=null && created.Created==created.Modified && firewall.Read().Times[program]==created,
                "simulated firewall creation and unchanged save");
            firewall.Block(program,2,4);
            var blocks=firewall.Read();
            Check(blocks[program]==2 && blocks.Times[program].Created==created.Created && blocks.Times[program].Modified>=created.Modified,
                "simulated profile and direction edit");
            var endpoint=new EndpointRule("","192.0.2.1","443","TCP",3,7,"Sample endpoint");
            firewall.BlockEndpoint(endpoint);
            var first=firewall.ReadEndpointRules().Single();
            firewall.BlockEndpoint(endpoint with {Direction=1,Note="Updated note"});
            var second=firewall.ReadEndpointRules().Single();
            Check(first.Times.Created!=null && first.Times.Created==second.Times.Created && second.Times.Modified>=first.Times.Modified &&
                first.Note==endpoint.Note && second.Note=="Updated note","simulated endpoint note, direction and dates");
            typeof(Dashboard).GetField("blocked",flags)!.SetValue(w,blocks);
            typeof(Dashboard).GetField("firewall",flags)!.SetValue(w,firewall);
            w.Show();
            w.Background=Appearance.Brush("BaseFill");
            Paint(w,"guide");
            Invoke("DismissGuide",w,new RoutedEventArgs());
            Paint(w,"dashboard");
            w.RulesNav.IsChecked=true;
            Paint(w,"firewall");
            Check(w.Programs.Columns[7].Visibility==Visibility.Visible,"firewall dates column");
            w.HomeNav.IsChecked=true;
            Paint(w);
            var now=DateTimeOffset.UtcNow;
            var rules=Enumerable.Range(0,24).Select(i=>new AccessRule($@"C:\Samples\sample{i:00}.exe",AccessScope.Internet,true)
                {Times=RuleTimes.New(now.AddDays(-3)).Edited(now)}).ToArray();
            Invoke("IndexAccess",(object)rules);
            w.LimitsNav.IsChecked=true;
            w.Height=660;
            Paint(w);
            w.RuleApps.SelectedItem=w.RuleApps.Items.Cast<object>().Single(row=>
                (string?)row.GetType().GetProperty("Key")?.GetValue(row)==rules[0].Path);
            Paint(w);
            // Hosted desktops may cap the window at 1024 px. Exercise both the clamp and the full drag.
            if(w.Inspector.MaxWidth<384)
            {
                Drag(w.InspectorGrip,-56);Paint(w);
                Check(w.Inspector.ActualWidth==w.Inspector.MaxWidth,"inspector respects workspace bound");
                Drag(w.InspectorGrip,(int)w.Inspector.ActualWidth-328);
                w.ApplySidebarState(true,save:false);Paint(w);
            }
            Drag(w.InspectorGrip,-56);
            Paint(w,"rules");
            Check(w.Inspector.ActualWidth==384,$"rule side panel resize, actual {w.Inspector.ActualWidth}, saved {view.InspectorWidth}");
            Check(w.SavedAccess.Children.Count==2,$"saved rule button and timestamps for {w.InspectName.Text}, actual {w.SavedAccess.Children.Count}");
            CheckTrack((ScrollViewer)w.Inspector.Child);
            CheckTrack(w.SpeedPage);
            w.ApplySidebarState(false,save:false);
            w.Width=980;
            Paint(w,"rules-narrow");
            Check(w.Inspector.ActualWidth>=300 && w.SpeedPage.ActualWidth+w.Inspector.ActualWidth<w.Workspace.ActualWidth,
                "narrow rule inspector and page remain separate");
            w.Width=1220;
            Paint(w);
            w.SpeedPage.ScrollToEnd();
            Paint(w);
            Check(w.SpeedPage.VerticalOffset>0,"page scrolls independently of grid");
            Drag(w.NavigationGrip,20);
            Check(view.NavigationWidth==224,"navigation drag");
            Drag(w.NavigationGrip,-20);
            Paint(w);
            Check(w.SidebarColumn.ActualWidth==204,"navigation returns to saved width");
            if(w.Devices.DetailCard.MaxWidth<361) w.ApplySidebarState(true,save:false);
            w.Devices.Visibility=Visibility.Visible;
            w.Devices.DetailCard.Visibility=Visibility.Visible;
            Paint(w);
            Drag(w.Devices.DeviceGrip,-26);
            Paint(w);
            Check(w.Devices.DetailCard.ActualWidth==361 && view.DeviceWidth==361,"device details width");
            w.Devices.DetailCard.Visibility=Visibility.Collapsed;
            w.Devices.Visibility=Visibility.Collapsed;
            w.ApplySidebarState(false,save:false);
            w.HomeNav.IsChecked=true;
            Paint(w);
            w.AppsNav.IsChecked=true;
            w.Programs.SelectedIndex=0;
            Paint(w);
            Check(w.Inspector.IsVisible && w.Board.ActualWidth<660,"narrow applications view before returning home");
            w.HomeNav.IsChecked=true;
            Check(w.Cards.Children.Count==7 && w.Cards.Children[4] is GridSplitter,"standard dashboard splitters available immediately after navigation");
            Paint(w);
            w.Height=790;
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Paint(w,"editing");
            Check(w.EditTools.IsVisible && w.WidgetGrid.Children.Count==8,"seven widgets and preview");
            var draft=(Placement[])typeof(Dashboard).GetField("draft",flags)!.GetValue(w)!;
            Check(Placement.Valid(draft) && draft[4].Y==0 && draft[6].Y>draft[4].Y,"two chart layout");
            var resize=(Thumb)w.WidgetGrid.Children.OfType<Grid>().Single(g=>(int)g.Tag==5).Children[2];
            void Press(System.Windows.Input.Key key)=>resize.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice,PresentationSource.FromVisual(w),Environment.TickCount,key)
                {RoutedEvent=UIElement.PreviewKeyDownEvent});
            Press(System.Windows.Input.Key.Right);
            Press(System.Windows.Input.Key.Enter);
            Check(draft[5].Width==Math.Floor(draft[4].Width*.66)+1,"unsnapped keyboard resize");
            w.SnapLayout.IsChecked=true;
            Press(System.Windows.Input.Key.Down);
            Press(System.Windows.Input.Key.Enter);
            Check(draft[5].Height==448 && draft[1].Height==100,"snapped height leaves neighbors unchanged");
            Press(System.Windows.Input.Key.Right);
            Press(System.Windows.Input.Key.Right);
            Press(System.Windows.Input.Key.Enter);
            Check(Placement.Valid(draft) && draft[5].Width==Math.Floor(draft[4].Width*.66)+1,"collision restores prior width");
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Paint(w,"grid");
            var savedLayout=view.Placements!.ToArray();
            foreach(double scale in new[]{1d,1.25,1.5})
            {
                w.Workspace.LayoutTransform=new ScaleTransform(scale,scale);
                Paint(w);
                Check(w.WidgetScroll.IsVisible && w.ChartPanel.ActualWidth>300 &&
                    w.WidgetScroll.ScrollableWidth<1 && w.ChartPanel.ActualWidth<=savedLayout[4].Width+1 &&
                    savedLayout.SequenceEqual(view.Placements!),$"layout preserved at {scale:P0} workspace scale");
            }
            w.Workspace.LayoutTransform=Transform.Identity;
            Paint(w);
            Check(w.WidgetGrid.Children.Count==7 && w.ChartPanel.Parent==w.WidgetGrid.Children[0],"custom grid position");
            Check(w.DetachChart.TranslatePoint(new Point(w.DetachChart.ActualWidth,0),w.ChartPanel).X<w.ChartPanel.ActualWidth &&
                w.DetachTable.TranslatePoint(new Point(w.DetachTable.ActualWidth,0),w.TablePanel).X<w.TablePanel.ActualWidth,
                "widget buttons inside grid bounds");
            w.Width=980;
            Paint(w,"compact");
            Check(w.ChartPanel.ActualWidth>300 && w.Graph.ActualHeight>45,"grid wraps to narrow dashboard");
            w.Programs.SelectedIndex=0;
            Paint(w,"compact-details");
            Check(w.Inspector.IsVisible && w.Board.ActualWidth>350,"inspector leaves dashboard usable");
            w.Programs.SelectedIndex=-1;
            w.Width=1220;
            Paint(w);
            var windows=Enumerable.Range(0,6).Select(i=>w.Detach(i,Place)).ToArray();
            foreach(var win in windows) Paint(win);
            DataGrid GridAt(int i)=>(DataGrid)((Border)((DockPanel)windows[i].Content).Children[^1]).Child;
            Paint(windows[0],"total");Paint(windows[1],"down");Paint(windows[5],"apps");
            Check(GridAt(0).Items.Count==3 && GridAt(1).Items.Count==24 && GridAt(2).Items.Count==25,"detached adapters, unassigned and directional apps");
            w.RangeBox.SelectedIndex=(int)Period.PreviousMonth;
            Paint(windows[1]);
            Check(GridAt(1).Items.Count==0,"widgets update when the selected period changes");
            w.RangeBox.SelectedIndex=(int)Period.Thirty;
            w.ScopeBox.SelectedIndex=2;
            Paint(windows[0]);
            Check(GridAt(0).Items.Count==1 && GridAt(1).Items.Count==0 && GridAt(2).Items.Count==24,"detached widgets respect scope");
            w.ScopeBox.SelectedIndex=0;
            w.HistoryNav.IsChecked=true;
            Paint(w);
            Check(w.TablePanel.IsVisible && w.Cards.Children.Count==7 && w.Cards.Children[4] is GridSplitter,"restore history grid with floating widgets");
            foreach(var window in windows) window.Close();
            w.HomeNav.IsChecked=true;
            Paint(w);
            Check(w.WidgetGrid.Children.Count==7 && w.ChartPanel.Parent==w.WidgetGrid.Children[0],"redock preserves placement");
            var saved=System.Text.Json.JsonSerializer.Deserialize<ViewPreferences>(File.ReadAllText(Path.Combine(dir.FullName,"view.json")))!;
            Check(saved.InspectorWidth==384 && saved.CustomLayout && saved.Placements?[5].Height==448,"save pane width and widget positions");
            void Header()
            {
                var strip=w.TopTelemetryButton;
                Check(strip.ActualHeight==w.LayoutButton.ActualHeight &&
                    Math.Abs(strip.TranslatePoint(new Point(),w.LayoutButton).Y)<1 &&
                    w.TopLatencyText.TranslatePoint(new Point(w.TopLatencyText.ActualWidth,0),strip).X<strip.ActualWidth,
                    "aligned telemetry and layout action");
            }
            Header();
            view.FixedWidgetPositions=false;
            view.Placements=Placement.Overview(1316);
            Invoke("ArrangeBoard");
            foreach(int selection in new[]{-1,0})
            {
                w.Programs.SelectedIndex=selection;
                foreach(int width in new[]{1693,1322,1693})
                {
                    w.Workspace.Width=width;
                    Paint(w);
                    Header();
                    Check(w.Inspector.IsVisible==(selection==0) && w.WidgetScroll.ScrollableWidth<1 &&
                        Math.Abs(w.ChartPanel.ActualWidth-w.WidgetScroll.ViewportWidth)<2 &&
                        view.Placements[4].Width==1316,$"responsive viewport {width} selection {selection} chart {w.ChartPanel.ActualWidth} viewport {w.WidgetScroll.ViewportWidth}");
                }
            }
            w.Programs.SelectedIndex=-1;
            w.Workspace.Width=double.NaN;
            Paint(w);
            view.Placements=[new(0,196,124,68),new(136,196,124,68),new(272,196,124,68),new(408,196,104,68),
                new(0,0,310,184),new(0,276,348,176),new(322,0,248,118)];
            Check(Placement.Valid(view.Placements),"minimum content layout");
            Invoke("ArrangeBoard");Invoke("Refresh");
            w.WidgetScroll.ScrollToHome();
            Paint(w,"minimum");
            Check(w.Graph.ActualHeight>=69 && w.Graph.ActualWidth>=201 && w.ChartTitle.IsVisible &&
                w.ChartRange.IsVisible && w.OverlayBox.IsVisible && !w.CompactLegend.IsVisible,"compact chart retains plot and primary controls");
            Check(w.TotalValue.IsVisible && w.DownValue.IsVisible && w.UpValue.IsVisible && w.AppCountValue.IsVisible &&
                w.TotalValue.FontSize>=18 && w.ViewAll.IsVisible && !w.ViewAllLabel.IsVisible && w.Programs.ActualHeight>=90,
                "compact values and applications table remain readable");
            w.LayoutButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Paint(w,"minimum-edit");
            Header();
            foreach(Grid slot in w.WidgetGrid.Children.OfType<Grid>())
            {
                var grips=slot.Children.OfType<Thumb>().Select(g=>new Rect(g.TranslatePoint(new Point(),slot),g.RenderSize)).ToArray();
                Check(grips.Length==9 && grips.Where((g,i)=>grips.Skip(i+1).Any(g.IntersectsWith)).Count()==0,
                    $"compact grips remain distinct on {slot.Tag}");
            }
            Invoke("CancelLayout",w,new RoutedEventArgs());
            view.CustomLayout=false;
            view.Columns=true;
            Invoke("ArrangeBoard");
            Paint(w,"columns");
            Check(w.SideSplit.IsVisible && w.CardSplit.ActualHeight>0 && w.ChartPanel.ActualWidth<w.Board.ActualWidth,"restore side-by-side layout");
        }
        finally{w.Shutdown();w.Close();dir.Delete(true);app.Shutdown();}
    }
}

public sealed class SimulatedPolicy
{
    public sealed class RuleList : System.Collections.Generic.List<dynamic>
    {
        public void Remove(string name)=>RemoveAll(rule=>rule.Name==name);
    }
    public RuleList Rules {get;}=new();
}
