using System.Reflection;

// Pure numeric policy and bounded telemetry, never Win32 or real handles.
internal static class TerminalPipeMetadataFixture
{
    internal static void Run(Type policy,Type traceType)
    {
        var matches=policy.GetMethod("Matches",BindingFlags.Static|BindingFlags.NonPublic)!;
        bool Match(params uint[] values)=>(bool)matches.Invoke(null,values.Cast<object>().ToArray())!;
        void Check(bool ok){if(!ok)throw new InvalidOperationException("TERMINAL_PIPE_METADATA_ASSERTION");}
        Check(Match(8,1,1,9,1,1));
        uint[][] rejected=[
            [0,1,1,9,1,1],[1,1,1,9,1,1],[4,1,1,9,1,1],[9,1,1,9,1,1],
            [12,1,1,9,1,1],[16,1,1,9,1,1],[8,1,1,0,1,1],[8,1,1,1,1,1],
            [8,1,1,8,1,1],[8,1,1,13,1,1],[8,1,1,17,1,1],
            [8,0,1,9,1,1],[8,2,1,9,1,1],[8,255,1,9,1,1],[8,1,0,9,1,1],[8,1,2,9,1,1],
            [8,1,1,9,0,1],[8,1,1,9,2,1],[8,1,1,9,255,1],[8,1,1,9,1,0],[8,1,1,9,1,2]
        ];
        foreach(var values in rejected)Check(!Match(values));
        var omitted=policy.GetMethod("MatchesOutboundServerOmitted",BindingFlags.Static|BindingFlags.NonPublic);
        if(omitted is null)throw new InvalidOperationException("TERMINAL_PIPE_ACCESS_RED: documented outbound-server omission absent");
        bool MatchOmitted(params uint[] values)=>(bool)omitted.Invoke(null,values.Cast<object>().ToArray())!;
        Check(MatchOmitted(8,1,1));
        foreach(var values in rejected.Where(row=>row[0]!=8||row[1]!=1||row[2]!=1))
            Check(!MatchOmitted(values[..3]));
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var trace=Activator.CreateInstance(traceType,nonPublic:true)!;
        var direction=traceType.GetNestedType("Direction",BindingFlags.NonPublic)!;
        var observe=traceType.GetMethod("ObservePipeMetadata",flags)!;
        var lines=traceType.GetMethod("Lines",flags)!;
        var cleanup=traceType.GetProperty("LocalCleanupKnown",flags)!;
        void Add(string role,uint? cf,uint? cm,uint? cc,uint? sf,uint? sm,uint? sc)=>
            observe.Invoke(trace,new object?[]{Enum.Parse(direction,role),cf,cm,cc,sf,sm,sc});
        Add("WRITE",8,1,1,9,1,1);
        Add("READ",null,null,0xffffffff,null,null,null);
        var rows=(string[])lines.Invoke(trace,null)!;
        Check(rows.Length==2&&rows[0]=="WINDOWS_CORE_TERMINAL_PROOF_PIPE_META=0,WRITE,00000008,00000001,00000001,00000009,00000001,00000001");
        Check(rows[1]=="WINDOWS_CORE_TERMINAL_PROOF_PIPE_META=1,READ,--------,--------,FFFFFFFF,NOT_QUERIED_DOCUMENTED_ACCESS");
        Add("WRITE",8,1,1,9,1,1);Add("READ",8,1,1,null,null,null);
        Check((bool)cleanup.GetValue(trace)!);
        Add("WRITE",8,1,1,9,1,1);
        rows=(string[])lines.Invoke(trace,null)!;
        Check(rows.Length==5&&rows[^1]=="WINDOWS_CORE_TERMINAL_PROOF_PRE_G_TRACE_OVERFLOW"&&!(bool)cleanup.GetValue(trace)!);
        var inconsistent=Activator.CreateInstance(traceType,nonPublic:true)!;
        observe.Invoke(inconsistent,new object?[]{Enum.Parse(direction,"READ"),(uint)8,(uint)1,(uint)1,(uint)9,(uint)1,(uint)1});
        Check(!(bool)cleanup.GetValue(inconsistent)!&&((string[])lines.Invoke(inconsistent,null)!).Length==1);
        Console.WriteLine("TERMINAL_PIPE_METADATA_POLICY=PASS; EXACT_REMOTE_REJECT; MAX_CURRENT_ONE; DOCUMENTED_OUTBOUND_OMISSION; CLOSED_UINTS; NO_NATIVE");
    }
}
