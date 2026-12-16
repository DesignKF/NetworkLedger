using NetworkLedger;

static class SharingRepairTests
{
    public static async Task Run(Action<bool,string> check)
    {
        var good=new SharingCheckItem("healthy","Already OK",ShareHealthSeverity.Ok,"",false);
        var first=new SharingCheckItem("a","First",ShareHealthSeverity.Issue,"",true);
        var second=first with {Key="b"};
        var third=first with {Key="c"};
        var reports=new List<SharingCheckItem>();
        var results=await SharingRepairs.Run([good,first,second,third,third],
            (key,_)=>key=="a"?throw new IOException("Denied"):Task.FromResult("Applied"),
            _=>Task.FromResult(new List<SharingCheckItem>{second,good with {Key="c"}}),reports.Add,default);
        check(!good.ShowFix && results.Count==3 && results[0].Retry && results[0].Detail=="Denied","healthy rows have no repair action and failure does not stop later repairs");
        check(results[1].ShowFix && results[1].Retry && !results[2].ShowFix,"only a verified change clears a repair");
        check(reports.Where(r=>r.Key=="c").Select(r=>r.StatusLabel).SequenceEqual(["Fixing…","Checking…","OK"]),"one progress sequence per repair");
        var missing=await SharingRepairs.Run([first],(_,_)=>Task.FromResult("Applied"),
            _=>Task.FromResult(new List<SharingCheckItem>()),_=>{},default);
        check(missing.Single().Retry,"vanished interface is unverified");
        using var cancel=new CancellationTokenSource();
        try
        {
            await SharingRepairs.Run([first],(_,_)=>{cancel.Cancel();return Task.FromResult("Applied");},
                _=>throw new Exception("inspected after cancellation"),_=>{},cancel.Token);
            throw new Exception("cancelled repair reported success");
        }
        catch(OperationCanceledException){check(true,"cancelled repair cannot report success");}
    }
}
