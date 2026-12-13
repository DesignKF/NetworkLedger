using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;

namespace NetworkLedger;

partial class DecisionDialog : Window
{
    internal DecisionDialog(string title,string prompt)
    {
        InitializeComponent();
        Title=title;
        Question.Text=prompt;
        AutomationProperties.SetName(this,title);
        AutomationProperties.SetHelpText(this,prompt);
        AutomationProperties.SetHelpText(Cancel,prompt);
        ContentRendered+=(_,_)=>Keyboard.Focus(Cancel);
    }

    void AcceptClick(object sender,RoutedEventArgs e)=>DialogResult=true;

    internal static bool Ask(Window owner,string title,string prompt)
    {
        var focus=Keyboard.FocusedElement as UIElement;
        var dialog=new DecisionDialog(title,prompt);
        if(owner.IsVisible) dialog.Owner=owner;
        else dialog.WindowStartupLocation=WindowStartupLocation.CenterScreen;
        try{return dialog.ShowDialog()==true;}
        finally
        {
            if(focus is {IsVisible:true,IsEnabled:true} && Window.GetWindow(focus)==owner)
                focus.Focus();
        }
    }
}
