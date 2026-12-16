using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace NetworkLedger;

partial class Dashboard
{
    bool editingNavigation;
    void EditNavigationClick(object sender,RoutedEventArgs e)
    {
        editingNavigation=!editingNavigation;
        if(editingNavigation && view.SidebarCollapsed) ApplySidebarState(false);
        EditNavigationGlyph.Text=editingNavigation?"\uE73E":"\uE70F";
        EditNavigation.ToolTip=editingNavigation?"Done rearranging":"Reorder sidebar";
        System.Windows.Automation.AutomationProperties.SetName(EditNavigation,(string)EditNavigation.ToolTip);
        foreach(var nav in defaultNav)
        {
            nav.Cursor=editingNavigation?Cursors.SizeAll:Cursors.Hand;
            if(nav.Template.FindName("NavGlyph",nav) is TextBlock glyph)
            {
                if(editingNavigation) glyph.Text="⠿";
                else glyph.ClearValue(TextBlock.TextProperty);
            }
        }
    }
    RadioButton[] defaultNav=[];
    readonly Dictionary<DataGrid,Visibility[]> defaultColumns=[];
    void InitializeCustomization()
    {
        view.Navigation??=[];
        view.ColumnOrder??=new();
        view.VisibleColumns??=new();
        defaultNav=NavItems.Children.OfType<RadioButton>().Skip(1).ToArray();
        var order=view.Navigation.Select(name=>defaultNav.FirstOrDefault(n=>n.Name==name))
            .OfType<RadioButton>().Concat(defaultNav).Distinct().ToArray();
        foreach(var nav in order)
        {
            NavItems.Children.Remove(nav);
            NavItems.Children.Add(nav);
            nav.ContextMenuOpening+=(_,_)=>FillNavigationMenu(nav);
            nav.ContextMenu=new ContextMenu();
            nav.AllowDrop=true;
            Point? start=null;
            nav.PreviewMouseLeftButtonDown+=(_,e)=>
            {
                start=e.GetPosition(NavItems);
                if(editingNavigation){nav.CaptureMouse();e.Handled=true;}
            };
            nav.PreviewMouseLeftButtonUp+=(_,e)=>
            {
                start=null;
                if(editingNavigation){nav.ReleaseMouseCapture();e.Handled=true;}
            };
            nav.PreviewMouseMove+=(_,e)=>
            {
                if(start is not {} origin || e.LeftButton!=MouseButtonState.Pressed ||
                    Math.Abs(e.GetPosition(NavItems).Y-origin.Y)<SystemParameters.MinimumVerticalDragDistance) return;
                start=null;
                nav.ReleaseMouseCapture();
                DragDrop.DoDragDrop(nav,new DataObject("NetworkLedger.Navigation",nav.Name),DragDropEffects.Move);
            };
            nav.Drop+=(_,e)=>
            {
                if(e.Data.GetData("NetworkLedger.Navigation") is string name && defaultNav.FirstOrDefault(n=>n.Name==name) is {} source)
                    MoveNavigation(source,NavItems.Children.IndexOf(nav));
            };
        }
        DataGrid[] grids=[Programs,RuleApps,DatesGrid,FlowTable,ListeningTable,EndpointGrid,SystemRulesGrid,
            Devices.GridClients,Devices.EventGrid,ToolsPaneView.DnsGrid,ToolsPaneView.AdaptersGrid,
            ToolsPaneView.SharingChecksGrid,ToolsPaneView.LocalSharesGrid,ToolsPaneView.PrintersGrid,
            ToolsPaneView.PingGrid,ToolsPaneView.TraceGrid,ToolsPaneView.PortsGrid,ToolsPaneView.DnsLookupGrid];
        foreach(var grid in grids)
        {
            grid.CanUserReorderColumns=true;
            defaultColumns[grid]=grid.Columns.Select(c=>c.Visibility).ToArray();
            if(view.ColumnOrder.GetValueOrDefault(grid.Name) is {} saved)
            {
                int display=0;
                foreach(int i in saved.Where(i=>i>=0 && i<grid.Columns.Count).Distinct())
                    grid.Columns[i].DisplayIndex=display++;
            }
            ApplyVisibility(grid);
            grid.ColumnReordered+=(_,_)=>{
                view.ColumnOrder[grid.Name]=grid.Columns.OrderBy(c=>c.DisplayIndex).Select(c=>grid.Columns.IndexOf(c)).ToArray();
                SaveView();
            };
            grid.PreviewMouseRightButtonUp+=(_,e)=>
            {
                var node=e.OriginalSource as DependencyObject;
                while(node is Visual && node!=grid && node is not DataGridColumnHeader) node=VisualTreeHelper.GetParent(node);
                if(node is DataGridColumnHeader header){e.Handled=true;ColumnMenu(grid,header);}
            };
        }
        Devices.CustomColumns=()=>ApplyVisibility(Devices.GridClients);
    }
    void FillNavigationMenu(RadioButton nav)
    {
        var menu=nav.ContextMenu!;
        menu.Items.Clear();
        int index=NavItems.Children.IndexOf(nav);
        void Add(string label,bool enabled,Action action)
        {
            var item=new MenuItem{Header=label,IsEnabled=enabled};
            item.Click+=(_,_)=>action();
            menu.Items.Add(item);
        }
        Add("Move up",index>1,()=>MoveNavigation(nav,index-1));
        Add("Move down",index<defaultNav.Length,()=>MoveNavigation(nav,index+1));
        Add("Reset menu order",true,()=>{
            foreach(var entry in defaultNav){NavItems.Children.Remove(entry);NavItems.Children.Add(entry);}
            view.Navigation=[];SaveView();
        });
    }
    internal void MoveNavigation(RadioButton nav,int index)
    {
        if(nav==HomeNav || index<1 || index>defaultNav.Length) return;
        NavItems.Children.Remove(nav);
        NavItems.Children.Insert(index,nav);
        view.Navigation=NavItems.Children.OfType<RadioButton>().Skip(1).Select(n=>n.Name).ToArray();
        SaveView();
    }
    string VisibilityKey(DataGrid grid)=>grid==Programs && Rules?"ProgramBlocks":grid.Name;
    void ApplyVisibility(DataGrid grid)
    {
        if(view.VisibleColumns.GetValueOrDefault(VisibilityKey(grid)) is not {} shown ||
            !shown.Any(i=>i>=0 && i<grid.Columns.Count)) return;
        for(int i=0;i<grid.Columns.Count;i++) grid.Columns[i].Visibility=ShowIf(shown.Contains(i));
    }
    void ChooseColumns(object sender,RoutedEventArgs e)=>ColumnMenu(SpeedPageOpen?RuleApps:History?DatesGrid:
        Rules && firewallTab==1?EndpointGrid:Rules && firewallTab==2?SystemRulesGrid:Programs,(Button)sender);
    void ColumnMenu(DataGrid grid,FrameworkElement anchor)
    {
        var menu=new ContextMenu{PlacementTarget=anchor,Placement=PlacementMode.Bottom};
        foreach(var col in grid.Columns.OrderBy(c=>c.DisplayIndex))
        {
            string? title=col.Header?.ToString()?.TrimEnd(' ','↓','↑');
            var item=new MenuItem{Header=string.IsNullOrEmpty(title)?"Actions":title,IsCheckable=true,
                IsChecked=col.Visibility==Visibility.Visible,StaysOpenOnClick=true};
            item.Click+=(_,_)=>{
                if(!item.IsChecked && grid.Columns.Count(c=>c.Visibility==Visibility.Visible)==1){item.IsChecked=true;return;}
                col.Visibility=ShowIf(item.IsChecked);
                view.VisibleColumns[VisibilityKey(grid)]=grid.Columns.Select((c,i)=>c.Visibility==Visibility.Visible?i:-1).Where(i=>i>=0).ToArray();
                SaveView();
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var reset=new MenuItem{Header="Reset columns"};
        reset.Click+=(_,_)=>{
            view.VisibleColumns.Remove(VisibilityKey(grid));
            view.ColumnOrder.Remove(grid.Name);
            for(int i=0;i<grid.Columns.Count;i++)
            {
                grid.Columns[i].DisplayIndex=i;
                grid.Columns[i].Visibility=defaultColumns[grid][i];
            }
            if(grid==Programs){fitted=null;Fit();}
            if(grid==Devices.GridClients){Devices.AllColumns.IsChecked=false;Devices.FitColumns();}
            if(grid==FlowTable) FlowAllColumns.IsChecked=false;
            SaveView();
        };
        menu.Items.Add(reset);
        menu.IsOpen=true;
    }
}
