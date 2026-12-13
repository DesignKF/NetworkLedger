using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;

namespace NetworkLedger;

partial class InputDialog : Window
{
    internal InputDialog(string title,string prompt,string initial="")
    {
        InitializeComponent();
        Title=title;
        Prompt.Text=prompt;
        ValueBox.Text=initial;
        AutomationProperties.SetName(this,title);
        AutomationProperties.SetHelpText(ValueBox,prompt);
        ContentRendered+=(_,_)=>{ValueBox.Focus();ValueBox.SelectAll();Appearance.Backdrop(this,2);};
    }

    void AcceptClick(object sender,RoutedEventArgs e)=>DialogResult=true;

    internal static string? Ask(Window owner,string title,string prompt,string initial="")
    {
        var focus=Keyboard.FocusedElement as UIElement;
        var dialog=new InputDialog(title,prompt,initial);
        if(owner.IsVisible) dialog.Owner=owner;
        else dialog.WindowStartupLocation=WindowStartupLocation.CenterScreen;
        try { return dialog.ShowDialog()==true ? dialog.ValueBox.Text.Trim() : null; }
        finally
        {
            if(focus is {IsVisible:true,IsEnabled:true} && Window.GetWindow(focus)==owner)
                focus.Focus();
        }
    }
}
