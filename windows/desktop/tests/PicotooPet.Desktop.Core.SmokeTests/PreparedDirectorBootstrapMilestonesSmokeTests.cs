using System.Reflection;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Services;

namespace PicotooPet.Desktop.Core.SmokeTests;

internal static class PreparedDirectorBootstrapMilestonesSmokeTests
{
    private const string Prefix="PICOTOOPET_BOOTSTRAP_STAGE_V1";
    private static readonly int[] CompleteStages=[0,1,2,3,4,5,6,7,8,9,10,11,12,15,16,17,18,19,20];
    internal static void Run()
    {
        var type=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorBootstrapMilestones");
        var parse=type?.GetMethod("Parse",BindingFlags.NonPublic|BindingFlags.Static);
        SmokeAssert.True(parse is not null,"PREPARED_DIRECTOR_BOOTSTRAP_MILESTONES_RED: bounded marker parser absent");
        var snapshot=typeof(P0MediaWorkerHost).Assembly.GetType("PicotooPet.Desktop.Services.ProductionReference.PreparedDirectorRuntimeSnapshot")!;
        var original=(string)snapshot.GetField("Bootstrap",BindingFlags.NonPublic|BindingFlags.Static)!.GetRawConstantValue()!;
        var diagnostic=(string)snapshot.GetMethod("DiagnosticBootstrap",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,null)!;
        const string runCall="runpy.run_path(sys.argv[0],run_name='__main__')";
        var boundary=original.IndexOf(runCall,StringComparison.Ordinal);
        SmokeAssert.True(boundary>0&&diagnostic.StartsWith(original[..boundary],StringComparison.Ordinal)
            &&diagnostic.EndsWith(original[(boundary+runCall.Length)..],StringComparison.Ordinal),
            "diagnostic-only bootstrap preserves exact original G gate and setup before runpy");
        SmokeAssert.True(diagnostic.IndexOf("def _prepared_bootstrap_observe(",StringComparison.Ordinal)==boundary
            &&diagnostic.Contains("268:20",StringComparison.Ordinal),"fixed monitor arms only at original runpy boundary, stops before execution import");
        JsonObject Read(string stderr,bool truncated=false)=>(JsonObject)parse!.Invoke(null,[stderr,truncated])!;
        static string Row(int id,int elapsed,int count)=>FormattableString.Invariant($"{Prefix} {id} {elapsed} {count}\n");
        static bool Flag(JsonObject result,string key)=>result[key]!.GetValue<bool>();
        static int Count(JsonObject result)=>result["stages"]!.AsArray().Count;
        static void NoAuthority(JsonObject result)
        {
            SmokeAssert.Equal("picotoopet.prepared-director-bootstrap-stage-progress/1",result["schema"]!.GetValue<string>(),"closed diagnostic sidecar");
            SmokeAssert.True(Flag(result,"candidate_only")&&Flag(result,"diagnostic_only")&&!Flag(result,"runtime_readiness_verified")
                &&!Flag(result,"enrollment_allowed")&&!Flag(result,"render_or_post_allowed"),"no diagnostic authority");
        }
        void Invalid(string raw,string reason,bool truncated=false)
        {
            var result=Read(raw,truncated);NoAuthority(result);
            SmokeAssert.True(!Flag(result,"valid")&&!Flag(result,"complete"),reason);
            SmokeAssert.Equal(0,Count(result),"invalid marker shape never promoted");
        }
        var complete=string.Concat(CompleteStages.Select((id,i)=>Row(id,i,i)))+Row(90,40,100);
        var ok=Read("ordinary private log [not copied]\n"+complete+"ordinary post-window log\n");
        NoAuthority(ok);SmokeAssert.True(Flag(ok,"valid")&&Flag(ok,"complete"),"closed finite ordered diagnostic window");
        SmokeAssert.Equal(CompleteStages.Length,Count(ok),"only fixed stage observations");
        SmokeAssert.Equal(90,ok["terminal_id"]!.GetValue<int>(),"window complete not runtime ready");
        SmokeAssert.True(!ok.ToJsonString().Contains("ordinary",StringComparison.Ordinal),"no raw stderr or locals");
        var partial=Read(Row(0,0,0)+Row(1,1,5)+Row(2,2,9));
        SmokeAssert.True(Flag(partial,"valid")&&!Flag(partial,"complete")&&partial["terminal_id"] is null,"terminated child may omit terminal; retain only actual stages");
        SmokeAssert.Equal(3,Count(partial),"actual incomplete prefix");
        var budget=Read(Row(0,0,0)+Row(1,1,2)+Row(91,4,65536));
        SmokeAssert.True(Flag(budget,"valid")&&!Flag(budget,"complete"),"bounded cap terminal never complete");
        var setup=Read(Row(94,0,0));
        SmokeAssert.True(Flag(setup,"valid")&&!Flag(setup,"complete"),"setup unavailable never readiness or uninstrumented launch");
        var missing=Read(Row(0,0,0)+Row(20,1,1)+Row(90,2,2));
        SmokeAssert.True(Flag(missing,"valid")&&!Flag(missing,"complete"),"window-end marker missing required milestones not complete");
        Invalid("ordinary only\n","absent marker");
        Invalid(complete,"truncated stream",true);
        Invalid(Row(0,0,0)+Row(1,1,1)+Row(1,2,3),"duplicate stage");
        Invalid(Row(0,0,0)+Row(2,2,2)+Row(1,3,3),"out of order stage");
        Invalid(Row(0,0,0)+Row(1,3,2)+Row(2,2,3),"elapsed regression");
        Invalid(Row(0,0,0)+Row(1,2,3)+Row(2,3,2),"callback count regression");
        Invalid(Row(0,0,0)+Row(1,1,0),"later stage requires actual callback");
        Invalid(Row(0,0,0)+Row(1,1,1)+Row(2,2,1),"distinct later stage cannot reuse prior callback");
        Invalid(Row(0,0,0)+Row(1,1,65536),"stage cannot be emitted at the hard callback cap");
        Invalid(Row(0,0,0)+Row(91,1,65537),"callback total beyond cap");
        foreach(var halfFallback in new[]{13,14})
        {
            var half=string.Concat(CompleteStages.Append(halfFallback).OrderBy(static id=>id).Select((id,i)=>Row(id,i,i)))+Row(90,40,100);
            var result=Read(half);
            SmokeAssert.True(Flag(result,"valid")&&!Flag(result,"complete"),"half-present fallback call cannot complete diagnostic window");
        }
        Invalid(Row(0,0,0)+Row(21,1,1),"unknown stage ID");
        Invalid(Row(0,0,0)+Row(95,1,1),"unknown terminal");
        Invalid(Row(0,0,0)+Row(90,1,1)+Row(91,2,2),"duplicate terminal");
        Invalid(Row(0,0,0)+Row(91,1,2)+Row(1,2,3),"stage after terminal");
        Invalid(Row(0,0,0)+$"{Prefix} 1 2 3 extra\n","trailing marker raw fields");
        Invalid(Row(0,0,0)+$"{Prefix} 1 -1 2\n","negative elapsed");
        Invalid(Row(0,0,0)+$"{Prefix} 1 9999999999999999999999999 2\n","overflow elapsed");
        Invalid(Row(0,0,0)+$"{Prefix} 1 2 9999999999999999999999\n","overflow callback count");
        Invalid(Row(0,0,0)+$"{Prefix} 1 2 3","unterminated final marker");
        Invalid(Row(0,0,0)+$"{Prefix} path-or-secret-do-not-copy\n","unadmitted raw body");
    }
}
