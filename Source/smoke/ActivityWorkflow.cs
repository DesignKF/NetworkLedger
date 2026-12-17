using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetworkLedger;

static class ActivityWorkflow
{
    static void Check(bool ok,string test)
    {
        if(!ok) throw new Exception("FAIL "+test);
        Console.WriteLine("PASS "+test);
    }

    static void Pump(Window window)
    {
        window.Dispatcher.Invoke(()=>{},DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    static void Capture(Window window,string name)
    {
        Pump(window);
        var bmp=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);
        bmp.Render(window);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        using var stream=File.Create(Path.Combine(AppContext.BaseDirectory,name+".png"));
        png.Save(stream);
    }

    static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    static void SendKey(UIElement target,Key key)
    {
        var source=PresentationSource.FromVisual(target);
        if(source==null) return;
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,source,0,key){RoutedEvent=Keyboard.PreviewKeyDownEvent});
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,source,0,key){RoutedEvent=Keyboard.KeyDownEvent});
    }

    internal static void Run(Application app)
    {
        var temp=Directory.CreateTempSubdirectory("Ledger-activity-");
        string history=Path.Combine(temp.FullName,"History");
        string edgeExe=Path.Combine(temp.FullName,"msedge.exe");
        string otherExe=Path.Combine(temp.FullName,"otherapp.exe");
        File.WriteAllText(edgeExe,"edge");
        File.WriteAllText(otherExe,"other");

        var ledger=new Ledger(history);
        var w=new Dashboard(ledger){Width=1240,Height=780,Left=-14000,Top=-14000,WindowStartupLocation=WindowStartupLocation.Manual,ShowInTaskbar=false};
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var flowBook=(FlowBook)typeof(Dashboard).GetField("flowBook",flags)!.GetValue(w)!;
        var bandwidth=(Bandwidth)typeof(Dashboard).GetField("bandwidth",flags)!.GetValue(w)!;
        var dnsField=typeof(Dashboard).GetField("dns",flags)!;

        try
        {
            dnsField.SetValue(w,new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["142.250.80.46"]=["edge.microsoft.com"]
            });
            w.ActivityProcessAliveProbe=(pid,_)=>pid is 4101 or 4102 or 5201;

            var now=DateTimeOffset.Now;
            var feed=new FlowFeed();
            // Edge: two live processes + one ended process, public & local destinations
            feed.Add(new(edgeExe,4101,IPAddress.Parse("142.250.80.46"),443,54001,true,1001),true,18_000);
            feed.Add(new(edgeExe,4101,IPAddress.Parse("142.250.80.46"),443,54001,true,1001),false,160_000);
            feed.Add(new(edgeExe,4101,IPAddress.Parse("192.168.1.25"),8080,54002,true,1001),false,25_000);
            feed.Add(new(edgeExe,4102,IPAddress.Parse("198.51.100.42"),443,54003,false,1002),true,12_000);
            feed.Add(new(edgeExe,4103,IPAddress.Parse("203.0.113.11"),443,54004,true,1003),false,4_000);
            // Unrelated app + extra apps to verify vertical scroll steadiness across live refresh
            feed.Add(new(otherExe,5201,IPAddress.Parse("1.1.1.1"),53,55001,false,2001),true,2_000);
            for(int k=0;k<18;k++)
            {
                string extraExe=Path.Combine(temp.FullName,$"extra{k:D2}.exe");
                File.WriteAllText(extraExe,"extra");
                feed.Add(new(extraExe,6000+k,IPAddress.Parse($"198.51.100.{100+k}"),443,56000+k,true,3000+k),false,100+k);
            }
            flowBook.Record(feed,now,elapsed:1.0);

            w.Show();
            w.ActivityNav.IsChecked=true;
            Pump(w);

            var pane=w.ActivityPaneView;
            var grid=pane.ActivityGrid;
            Check(pane.IsVisible && pane.Rows.Count==20,"Activity view opens with 20 top-level apps");

            // Test Light & Dark themes on Activity view (verify DataGrid & rows use themed surface, never white in Dark mode)
            for(int t=0;t<2;t++)
            {
                w.ThemeChoice.SelectedIndex=t;
                Pump(w);
                Check(Appearance.Dark==(t==1),$"Activity theme switch {(t==0?"Light":"Dark")}");
                var expectedPanel=(SolidColorBrush)w.FindResource("PanelFill");
                var gridBg=grid.Background as SolidColorBrush;
                var row0=grid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
                var rowBg=row0?.Background as SolidColorBrush;
                if(t==1)
                {
                    int lum=rowBg==null?255:(rowBg.Color.R+rowBg.Color.G+rowBg.Color.B)/3;
                    Check(gridBg!=null && gridBg.Color==expectedPanel.Color &&
                          rowBg!=null && rowBg.Color==expectedPanel.Color && lum<80,
                        "ActivityGrid and DataGridRow use dark themed background (not white) in Dark mode");
                }
                else
                {
                    Check(gridBg!=null && gridBg.Color==expectedPanel.Color &&
                          rowBg!=null && rowBg.Color==expectedPanel.Color,
                        "ActivityGrid and DataGridRow match Light theme PanelFill");
                }
                Capture(w,t==0?"activity-light":"activity-dark");
            }

            // Keyboard navigation: focus grid, select Edge, Right expands app -> shows 3 processes (2 live + 1 ended)
            string edgeAppKey=ActivityKeys.App(edgeExe);
            var edgeRow=pane.Rows.Single(r=>r.Key==edgeAppKey);
            grid.Focus();
            grid.SelectedItem=edgeRow;
            Pump(w);
            SendKey(grid,Key.Right);
            Pump(w);
            Check(pane.ExpandedKeys.Contains(edgeAppKey) && pane.Rows.Count(r=>r.Kind==ActivityNodeKind.Process)==3 &&
                pane.Rows.Any(r=>r.Kind==ActivityNodeKind.Process && r.DisplayName.Contains("Running")) &&
                pane.Rows.Any(r=>r.Kind==ActivityNodeKind.Process && r.DisplayName.Contains("Ended")),
                "Right arrow expands app to reveal multiple running and ended processes");

            // Right arrow again moves to first process, Right again expands process to show connections
            SendKey(grid,Key.Right);
            Pump(w);
            Check(pane.SelectedRow?.Kind==ActivityNodeKind.Process,"Right arrow moves into first child process");
            SendKey(grid,Key.Right);
            Pump(w);
            Check(pane.Rows.Any(r=>r.Kind==ActivityNodeKind.Connection && r.Snapshot.Endpoint=="142.250.80.46:443" && r.Hostname=="edge.microsoft.com") &&
                pane.Rows.Any(r=>r.Kind==ActivityNodeKind.Connection && r.Country=="Local"),
                "Right arrow expands process to show live connections with host and Local/Unknown country");

            // Move down into first connection and verify right-hand inspector separates Connection Properties from Rules
            SendKey(grid,Key.Right);
            Pump(w);
            var selectedConnRef=pane.SelectedRow!;
            Check(selectedConnRef.Kind==ActivityNodeKind.Connection &&
                pane.PropertiesHeading.Text=="Connection Properties" &&
                pane.RulesScopeText.Text.Contains("This connection") &&
                pane.ActivityChart.IsVisible,
                "selecting connection updates right-hand inspector, Properties vs Rules, and live chart without leaving list");

            // Scroll down slightly & verify live refresh keeps expansion, exact selected row instance, and scroll offset steady
            ScrollViewer? FindSv(DependencyObject root)
            {
                for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                {
                    var ch=VisualTreeHelper.GetChild(root,i);
                    if(ch is ScrollViewer sv) return sv;
                    if(FindSv(ch) is { } nested) return nested;
                }
                return null;
            }
            var scroll=FindSv(grid);
            double beforeScroll=0;
            if(scroll!=null && scroll.ScrollableHeight>4)
            {
                scroll.ScrollToVerticalOffset(3);
                Pump(w);
                beforeScroll=scroll.VerticalOffset;
            }

            // Live refresh steadiness: push new traffic tick & verify expansion, exact row instance, scroll, and selection stay steady
            var feed2=new FlowFeed();
            feed2.Add(new(edgeExe,4101,IPAddress.Parse("142.250.80.46"),443,54001,true,1001),false,240_000);
            feed2.Add(new(otherExe,5201,IPAddress.Parse("1.1.1.1"),53,55001,false,2001),true,3_500);
            flowBook.Record(feed2,now.AddSeconds(1),elapsed:1.0);
            w.ShowActivity(now.LocalDateTime.AddSeconds(1));
            pane.RecordLiveSample(DateTime.UtcNow,1.0);
            Pump(w);
            Check(ReferenceEquals(pane.ActivityGrid.SelectedItem,selectedConnRef) &&
                pane.ExpandedKeys.Contains(edgeAppKey) &&
                selectedConnRef.Snapshot.DownRateBytes==240_000 &&
                (scroll==null || Math.Abs(scroll.VerticalOffset-beforeScroll)<0.5),
                "live refresh updates rates in-place while keeping expansion, scroll offset, and selected row instance steady");

            // Inline quick edit on Edge's app row: set 200 KiB/s Download limit right in Activity view
            pane.OpenInlineEditor(edgeRow.Snapshot,focusBlock:false);
            Pump(w);
            Check(pane.InlineEditorCard.IsVisible && pane.InlineEditorScopeBadge.Text.Contains("Application"),
                "inline quick editor opens on Edge app scope without leaving Activity view");
            pane.InlineUnitBox.SelectedIndex=0; // KiB/s
            pane.InlineDownBox.Text="200";
            pane.InlineUpBox.Text="0";
            Click(pane.InlineSaveBtn);
            Pump(w);
            Check(!pane.InlineEditorCard.IsVisible &&
                bandwidth.Limits.Any(c=>ActivityRuleEditor.IsAppScopeCap(c,edgeExe) && c.Download==200) &&
                !bandwidth.Limits.Any(c=>c.Path.Equals(otherExe,StringComparison.OrdinalIgnoreCase)),
                "inline quick edit saves 200 KiB/s limit to shared Traffic Rules without touching unrelated app");

            // Re-select child connection -> verify inheritance banner ("No rule on this connection · Inherits ...") and Go to rule
            grid.SelectedItem=selectedConnRef;
            Pump(w);
            Check(pane.RulesDirectText.Text.Contains("No rule on this connection") &&
                pane.RulesEffectiveText.Text.Contains("200 KiB/s") &&
                pane.InheritanceBanner.IsVisible &&
                pane.InheritanceText.Text.Contains("Inherits") &&
                pane.GoToRuleButton.IsVisible,
                "child connection displays direct vs effective rule and inheritance notice with Go to rule");

            Click(pane.GoToRuleButton);
            Pump(w);
            Check(pane.SelectedKey==edgeAppKey,"Go to rule navigates directly to parent Edge app row");

            // Reverse the rule inline and verify clean removal without changing unrelated traffic
            pane.OpenInlineEditor(pane.SelectedRow!.Snapshot,focusBlock:false);
            Pump(w);
            Click(pane.InlineRemoveBtn);
            Pump(w);
            Check(bandwidth.Limits.Count==0 && pane.RulesEffectiveText.Text.Contains("Unrestricted"),
                "reversing supported rule removes it cleanly and restores unrestricted state");

            // Left arrow collapses app cleanly
            SendKey(grid,Key.Left);
            Pump(w);
            Check(!pane.ExpandedKeys.Contains(edgeAppKey) && pane.Rows.Count==20,
                "Left arrow collapses expanded app cleanly");
        }
        finally
        {
            w.Shutdown();
            w.Close();
            temp.Delete(true);
        }
    }
}
