using System.Windows;

namespace NetworkLedger;

partial class FirewallRuleDialog : Window
{
    public int DirectionMask { get; private set; } = 3;
    public int ProfileMask { get; private set; } = 7;

    internal FirewallRuleDialog(string path,int initialDirection=3,int initialProfiles=7)
    {
        InitializeComponent();
        AppPathBox.Text=path;
        DirChoice.ItemsSource=new[]{"Both inbound & outbound","Outbound only","Inbound only"};
        DirChoice.SelectedIndex=initialDirection switch { 2=>1, 1=>2, _=>0 };
        ProfDomain.IsChecked=(initialProfiles & 1)!=0;
        ProfPrivate.IsChecked=(initialProfiles & 2)!=0;
        ProfPublic.IsChecked=(initialProfiles & 4)!=0;
        ContentRendered+=(_,_)=>Appearance.Backdrop(this,2);
    }

    void ApplyClick(object sender,RoutedEventArgs e)
    {
        DirectionMask=DirChoice.SelectedIndex switch { 1=>2, 2=>1, _=>3 };
        ProfileMask=(ProfDomain.IsChecked==true?1:0)|(ProfPrivate.IsChecked==true?2:0)|(ProfPublic.IsChecked==true?4:0);
        if(ProfileMask==0){ MessageBox.Show(this,"Select at least one Windows network profile.","Firewall block"); return; }
        DialogResult=true;
    }
}
