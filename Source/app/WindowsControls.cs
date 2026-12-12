using System.Diagnostics;
using System.Security.Principal;

namespace NetworkLedger;

sealed class Firewall
{
    public const string Group = "Network Ledger (managed)";
    readonly dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2",true)!)!;
    public Dictionary<string,int> Read()
    {
        var result = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic rule in policy.Rules)
        {
            if ((string?)rule.Grouping != Group || !(bool)rule.Enabled || (int)rule.Action != 0) continue;
            string? path = rule.ApplicationName;
            if (string.IsNullOrWhiteSpace(path)) continue;
            int direction = (int)rule.Direction;
            if (direction is not (1 or 2) || (string)rule.Name != Usage.RuleName(path,direction==2)) continue;
            result[path] = result.GetValueOrDefault(path) | direction;
        }
        return result;
    }
    public bool SomeActiveProfileDisabled()
    {
        int active = policy.CurrentProfileTypes;
        foreach (int profile in new[]{1,2,4})
            if ((active & profile)!=0 && !(bool)policy.FirewallEnabled[profile]) return true;
        return false;
    }
    public static bool IsProtected(string path)
    {
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\')+"\\";
        return path.StartsWith(win,StringComparison.OrdinalIgnoreCase)
            || string.Equals(path,Environment.ProcessPath,StringComparison.OrdinalIgnoreCase);
    }

    public void Block(string path)
    {
        path=Path.GetFullPath(path);
        if (!Usage.LooksLikeExe(path) || !File.Exists(path) || IsProtected(path))
            throw new InvalidOperationException("Choose an existing, non-system desktop executable.");
        var added = new List<string>();
        try
        {
            foreach(bool outbound in new[]{true,false})
            {
                string name=Usage.RuleName(path,outbound);
                dynamic? old=Find(name);
                if(old is not null)
                {
                    CheckOwner(old,path);
                    if (!(bool)old.Enabled || (int)old.Action!=0 || (int)old.Direction!=(outbound?2:1))
                        throw new InvalidOperationException("An existing rule was edited. Unblock this app before blocking it again.");
                    continue;
                }
                dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule",true)!)!;
                rule.Name=name;
                rule.Description="Network Ledger block for "+path;
                rule.Grouping=Group;
                rule.ApplicationName=path;
                rule.Protocol=256; // all protocols
                rule.Direction=outbound?2:1;
                rule.Profiles=7; // domain, private, public
                rule.Action=0;
                rule.Enabled=true;
                policy.Rules.Add(rule);
                added.Add(name);
            }
        }
        catch(Exception error)
        {
            foreach(string name in added)
            {
                try { policy.Rules.Remove(name); }
                catch (Exception rollback) { throw new AggregateException("Could not undo a partial block. Use Unblock or Windows Defender Firewall to remove the managed rule.",error,rollback); }
            }
            throw;
        }
    }
    public void Unblock(string path)
    {
        foreach(bool outbound in new[]{true,false})
        {
            string name=Usage.RuleName(path,outbound);
            dynamic? rule=Find(name);
            if(rule is null) continue;
            CheckOwner(rule,path);
            policy.Rules.Remove(name);
        }
    }
    dynamic? Find(string name)
    {
        // Enumerate rather than assuming every COM failure means “rule not found”.
        foreach(dynamic rule in policy.Rules) if(string.Equals((string)rule.Name,name,StringComparison.Ordinal)) return rule;
        return null;
    }
    static void CheckOwner(dynamic rule,string path)
    {
        if((string?)rule.Grouping!=Group || !string.Equals((string?)rule.ApplicationName,path,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to modify a firewall rule not owned by Network Ledger.");
    }
}
static class Startup
{
    public static string Name => "Network Ledger ("+WindowsIdentity.GetCurrent().User!.Value+")";
    static dynamic Folder()
    {
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }
    public static bool Present()
    {
        foreach(dynamic job in Folder().GetTasks(0)) if ((string)job.Name==Name) return true;
        return false;
    }
    public static void Change(bool enabled)
    {
        dynamic folder=Folder();
        if (!enabled) { if(Present()) folder.DeleteTask(Name,0); return; }
        using var identity=WindowsIdentity.GetCurrent();
        dynamic service=Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service",true)!)!;
        service.Connect();
        dynamic task=service.NewTask(0);
        task.RegistrationInfo.Description="Start local Network Ledger monitoring at sign-in (tray icon).";
        task.Principal.UserId=identity.Name;
        task.Principal.LogonType=3;
        task.Principal.RunLevel=1;
        task.Settings.Enabled=true;
        task.Settings.ExecutionTimeLimit="PT0S";
        task.Settings.DisallowStartIfOnBatteries=false;
        task.Settings.StopIfGoingOnBatteries=false;
        dynamic trigger=task.Triggers.Create(9);
        trigger.UserId=identity.Name;
        dynamic action=task.Actions.Create(0);
        action.Path=Environment.ProcessPath;
        action.Arguments="--tray";
        action.WorkingDirectory=AppContext.BaseDirectory;
        folder.RegisterTaskDefinition(Name,task,6,identity.Name,null,3,null);
    }
}
