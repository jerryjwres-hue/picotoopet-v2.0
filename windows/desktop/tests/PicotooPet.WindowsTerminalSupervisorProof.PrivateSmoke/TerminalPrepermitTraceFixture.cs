using System.Reflection;

// Reflection makes absence the explicit semantic RED; no private native calls.
internal static class TerminalPrepermitTraceFixture
{
    internal static void Run(Type type)
    {
        var target=Activator.CreateInstance(type,nonPublic:true)!;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        void Call(string method,params object[] args)=>type.GetMethod(method,flags)!.Invoke(target,args);
        object E(string nested,string value)=>Enum.Parse(type.GetNestedType(nested,BindingFlags.NonPublic)!,value);
        void Begin(string direction,string operation)=>Call("Begin",E("Direction",direction),E("Operation",operation));
        string[] Lines()=>(string[])type.GetMethod("Lines",flags)!.Invoke(target,null)!;
        void Check(bool ok){if(!ok)throw new InvalidOperationException("TERMINAL_PREPERMIT_TRACE_ASSERTION");}
        Begin("PARENT","TOKEN");Call("Passed");
        Begin("READ","CREATE_PIPE");Call("Native",true,12345);
        Begin("READ","DUPLICATE_HANDLE");Call("Native",false,5);
        Call("Managed",new IOException("PRIVATE_SECRET_PATH_HANDLE")); // not replace exact native error
        Begin("WRITE","CONNECT");Call("Managed",new UnauthorizedAccessException("PRIVATE_SECRET_PATH_HANDLE"));
        Begin("PARENT","IDLE");Call("Logical",false);
        Begin("WRITE","TOKEN_OWNER_MATCH");Call("ObservedOwnerMatch",false);
        var observed=Lines();
        Check(observed.Length==6&&observed[0].EndsWith("PARENT,TOKEN,OK,00000000",StringComparison.Ordinal)&&
            observed[1].EndsWith("READ,CREATE_PIPE,OK,00000000",StringComparison.Ordinal)&&
            observed[2].EndsWith("READ,DUPLICATE_HANDLE,WIN32,00000005",StringComparison.Ordinal)&&
            observed[3].EndsWith("WRITE,CONNECT,MANAGED_UNAUTHORIZED,80070005",StringComparison.Ordinal)&&
            observed[4].EndsWith("PARENT,IDLE,LOGICAL_MISMATCH,00000000",StringComparison.Ordinal)&&
            observed[5].EndsWith("WRITE,TOKEN_OWNER_MATCH,OWNER_MISMATCH,00000000",StringComparison.Ordinal));
        Call("TaskResult",E("Direction","WRITE"),E("Operation","WAIT_CONNECTION"),Task.CompletedTask);
        Call("TaskResult",E("Direction","WRITE"),E("Operation","CONNECT"),Task.FromException(new UnauthorizedAccessException("PRIVATE_SECRET_PATH_HANDLE")));
        Call("TaskResult",E("Direction","READ"),E("Operation","CONNECT"),Task.FromCanceled(new CancellationToken(true)));
        observed=Lines();
        Check(observed.Length==9&&observed[6].EndsWith("WRITE,WAIT_CONNECTION,OK,00000000",StringComparison.Ordinal)&&
            observed[7].EndsWith("WRITE,CONNECT,MANAGED_UNAUTHORIZED,80070005",StringComparison.Ordinal)&&
            observed[8].EndsWith("READ,CONNECT,TASK_CANCELLED,00000000",StringComparison.Ordinal));
        Check(!string.Join('\n',observed).Contains("PRIVATE_SECRET_PATH_HANDLE",StringComparison.Ordinal));
        var localKnown=type.GetProperty("LocalCleanupKnown",flags);
        if(localKnown is null)throw new InvalidOperationException("TERMINAL_PREPERMIT_CLEANUP_RED: local closure latching absent");
        Check((bool)localKnown.GetValue(target)!);
        var unfinished=new TaskCompletionSource();
        Call("TaskResult",E("Direction","READ"),E("Operation","WAIT_CONNECTION"),unfinished.Task);
        Check(!(bool)localKnown.GetValue(target)!&&Lines()[^1].EndsWith("READ,WAIT_CONNECTION,TASK_PENDING,00000000",StringComparison.Ordinal));
        unfinished.SetResult();
        Check(!(bool)localKnown.GetValue(target)!); // a later completion cannot manufacture known cleanup
        var second=Activator.CreateInstance(type,nonPublic:true)!;
        var close=type.Assembly.GetType("PicotooPet.Desktop.Core.OwnerReview.TerminalSupervisorNativePair")!
            .GetMethod("CloseLocal",BindingFlags.Static|BindingFlags.NonPublic)!;
        var firstError=new IOException("PRIVATE_SECRET_PATH_HANDLE");
        var laterError=new IOException("PRIVATE_SECRET_PATH_HANDLE");
        var bad=new ProbeDisposable(laterError);var good=new ProbeDisposable(null);
        var preserved=close.Invoke(null,new object?[]{bad,second,E("Direction","READ"),E("Operation","CLEANUP_CLIENT"),firstError});
        var final=close.Invoke(null,new object?[]{good,second,E("Direction","WRITE"),E("Operation","CLEANUP_SERVER"),preserved});
        Check(ReferenceEquals(final,firstError)&&bad.Calls==1&&good.Calls==1&&!(bool)localKnown.GetValue(second)!);

        for(var i=0;i<200;i++){Begin("PARENT","TOKEN");Call("Passed");}
        observed=Lines();Check(observed.Length==137&&observed[^1]=="WINDOWS_CORE_TERMINAL_PROOF_PRE_G_TRACE_OVERFLOW");
        Check(observed[2].EndsWith("READ,DUPLICATE_HANDLE,WIN32,00000005",StringComparison.Ordinal));
        Console.WriteLine("TERMINAL_PREPERMIT_TRACE=PASS; CPU_ONLY; CLOSED_NUMERIC_DIAGNOSTICS");
    }

    private sealed class ProbeDisposable(Exception? failure):IDisposable
    {
        internal int Calls {get;private set;}
        public void Dispose(){Calls++;if(failure is not null)throw failure;}
    }
}
