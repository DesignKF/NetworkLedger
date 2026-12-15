using NetworkLedger;

static class SetupPayloadTests
{
    sealed class ReportTo(Action<SetupProgress> report):IProgress<SetupProgress>
    {
        public void Report(SetupProgress value)=>report(value);
    }

    public static void Run(string root,Action<bool,string> check)
    {
        var src=Directory.CreateDirectory(Path.Combine(root,"Package")).FullName;
        var dst=Path.Combine(root,"Installed App");
        string incoming=Path.Combine(src,"NetworkLedger.exe");
        File.WriteAllText(incoming,"v1");
        Directory.CreateDirectory(Path.Combine(src,"WinDivert"));
        var relative=Path.Combine("WinDivert","WinDivert64.sys");
        var driver=Path.Combine(dst,relative);
        File.WriteAllText(Path.Combine(src,relative),"driver1");
        var progress=new ReportTo(_=>{});
        SetupPayload.Install(src,dst,progress,default);
        var exe=Path.Combine(dst,"NetworkLedger.exe");
        File.WriteAllText(incoming,"v2");
        using(var held=File.Open(driver,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            var stamp=File.GetLastWriteTimeUtc(driver);
            long bytes=SetupPayload.Install(src,dst,progress,default);
            check(bytes==9 && File.ReadAllText(exe)=="v2" && File.GetLastWriteTimeUtc(driver)==stamp,
                "upgrade replaces same-length changed application and skips identical loaded driver");
            if(OperatingSystem.IsWindows())
            {
                File.WriteAllText(incoming,"v3");
                File.WriteAllText(Path.Combine(src,relative),"driver2");
                bool busy=false;
                try{SetupPayload.Install(src,dst,progress,default);}
                catch(SetupFileBusyException ex){busy=ex.Message.Contains(driver);}
                check(busy && File.ReadAllText(exe)=="v2" && File.ReadAllText(driver)=="driver1",
                    "changed locked driver is identified before any application file changes");
            }
        }
        File.WriteAllText(Path.Combine(src,relative),"driver2");
        File.WriteAllText(incoming,"v3");
        var collision=Path.Combine(dst,"unexpected.dll");
        File.WriteAllText(Path.Combine(src,"unexpected.dll"),"new");
        var conflict=new ReportTo(p=>{if(p.Percent==70) File.WriteAllText(collision,"unrelated");});
        bool failed=false;
        try{SetupPayload.Install(src,dst,conflict,default);}
        catch(IOException){failed=true;}
        check(failed && File.ReadAllText(exe)=="v2" && File.ReadAllText(driver)=="driver1" &&
            File.ReadAllText(collision)=="unrelated" && !Directory.EnumerateDirectories(dst,".nl-setup-*").Any(),
            "rollback preserves installed payload and competing file on commit failure");
        File.Delete(collision);
        SetupPayload.Install(src,dst,progress,default);
        check(File.ReadAllText(driver)=="driver2" && File.ReadAllText(exe)=="v3","upgrade succeeds after file lock is released");
    }
}
