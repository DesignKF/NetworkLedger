using System.Windows;

namespace NetworkLedger;

enum ConnectionDecision { Allow, BlockAll, BlockPublic, MuteApp }

partial class ConnectionPromptDialog : Window
{
    internal ConnectionDecision Decision { get; private set; } = ConnectionDecision.Allow;

    internal ConnectionPromptDialog(string appPath,string signatureSummary,string endpointSummary)
    {
        InitializeComponent();
        Headline.Text=$"{Usage.FileName(appPath)} attempted a new network connection";
        Subline.Text=signatureSummary;
        PathBox.Text=appPath;
        MetaText.Text=string.IsNullOrWhiteSpace(endpointSummary)?"No remote endpoint details cached yet.":endpointSummary;
        ContentRendered+=(_,_)=>Appearance.Backdrop(this,2);
    }

    void AllowClick(object sender,RoutedEventArgs e){Decision=ConnectionDecision.Allow;DialogResult=true;}
    void BlockClick(object sender,RoutedEventArgs e){Decision=ConnectionDecision.BlockAll;DialogResult=true;}
    void BlockPublicClick(object sender,RoutedEventArgs e){Decision=ConnectionDecision.BlockPublic;DialogResult=true;}
    void MuteClick(object sender,RoutedEventArgs e){Decision=ConnectionDecision.MuteApp;DialogResult=true;}
}
