using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using PicotooPet.Desktop.Core.Contracts;

namespace PicotooPet.Desktop.Services.ProductionReference;

// Diagnostic-only, fixed bounded observations. No stack, locals, source text,
// module path, ordinary stderr or authority leaves this narrow numeric report.
internal static class PreparedDirectorBootstrapMilestones
{
    private const string Prefix="PICOTOOPET_BOOTSTRAP_STAGE_V1";
    private const int MaximumCallbacks=65536,MaximumRecords=32,MaximumElapsedMs=30*60*1000;
    private static readonly int[] RequiredStages=[0,1,2,3,4,5,6,7,8,9,10,11,12,15,16,17,18,19,20];
    internal const string Leaf="candidate-bootstrap-stage-progress-private.json";

    // Executed only by the explicit diagnostic bootstrap AFTER G and after all of
    // the original imports/setup, immediately before the original runpy invocation.
    // The caller supplies the fixed, reviewed code/line map; no user arguments select it.
    internal const string MonitorCode="""
def _prepared_bootstrap_observe(body, targets, stop_stage, callback_limit):
    monitor = getattr(sys, 'monitoring', None)
    clock_module = sys.modules.get('time')
    clock = getattr(clock_module, 'monotonic_ns', None)
    tool = 3
    def unavailable():
        sys.stderr.write('PICOTOOPET_BOOTSTRAP_STAGE_V1 94 0 0\n')
        sys.stderr.flush()
        raise SystemExit(75)
    if monitor is None or clock is None or not 1 <= callback_limit <= 65536:
        unavailable()
    try:
        occupied = monitor.get_tool(3) is not None or monitor.get_tool(4) is not None
    except Exception:
        unavailable()
    if occupied:
        unavailable()
    main_thread = threading.get_ident()
    origin = clock()
    active = False
    owns = False
    terminal = False
    callbacks = 0
    last_stage = -1
    selected = {}
    emitted = set()
    def emit(stage):
        elapsed = (clock() - origin) // 1000000
        if not 0 <= elapsed <= 1800000:
            raise RuntimeError("bounded monitor clock")
        sys.stderr.write(f'PICOTOOPET_BOOTSTRAP_STAGE_V1 {stage} {elapsed} {callbacks}\n')
        sys.stderr.flush()
    def cleanup():
        nonlocal active, owns
        active = False
        if not owns:
            return True
        ok = True
        try:
            monitor.set_events(tool, 0)
        except Exception:
            ok = False
        for code in selected:
            try:
                monitor.set_local_events(tool, code, 0)
            except Exception:
                ok = False
        for event in (monitor.events.PY_START, monitor.events.LINE):
            try:
                monitor.register_callback(tool, event, None)
            except Exception:
                ok = False
        try:
            monitor.free_tool_id(tool)
        except Exception:
            ok = False
        owns = False
        return ok
    def finish(status, running=True):
        nonlocal terminal, active
        if terminal:
            return
        active = False
        terminal = True
        cleaned = cleanup()
        if not cleaned:
            status = 92
        try:
            emit(status)
        except Exception:
            pass
        # A diagnostic output/callback failure with successful cleanup leaves
        # application behavior alone. Unverifiable cleanup must not let a still
        # enabled tool run unbounded; do not replace an already unwinding exception.
        if not cleaned and running:
            raise SystemExit(76)
    def count():
        nonlocal callbacks
        if not active:
            return False
        callbacks += 1
        if callbacks >= callback_limit:
            finish(91)
            return False
        return True
    # Only the fixed invocation map declares nested phases. Count every callback
    # before checking eligibility; an early occurrence must remain discoverable
    # when the exact enclosing main/import anchor is subsequently observed.
    def phase_state(stages):
        window = stages.get('phase')
        if window is None:
            return 1
        before, after = window
        if last_stage >= after:
            return 2
        return 1 if before in emitted else 0
    def on_start(code, offset):
        if not count():
            return None
        try:
            stages = targets.get((code.co_filename, code.co_name, code.co_firstlineno))
            if stages is None:
                return monitor.DISABLE
            # A daemon seeing the same code must not disable discovery for main.
            if threading.get_ident() != main_thread:
                return None
            state = phase_state(stages)
            if state == 0:
                return None
            if state == 2:
                return monitor.DISABLE
            if code not in selected:
                if len(selected) >= 16:
                    finish(92)
                    return None
                selected[code] = stages
                monitor.set_local_events(tool, code, monitor.events.LINE)
            return monitor.DISABLE
        except Exception:
            finish(92)
            return None
    def on_line(code, line):
        nonlocal last_stage
        if not count():
            return None
        try:
            if threading.get_ident() != main_thread:
                return None
            stages = selected[code]
            state = phase_state(stages)
            if state == 0:
                return None
            if state == 2:
                return monitor.DISABLE
            stage = stages.get(line)
            if stage is None:
                return monitor.DISABLE
            if stage in emitted:
                return monitor.DISABLE
            if stage <= last_stage:
                finish(92)
                return None
            emit(stage)
            emitted.add(stage)
            last_stage = stage
            if stage == stop_stage:
                finish(90)
                return None
            return monitor.DISABLE
        except Exception:
            finish(92)
            return None
    try:
        monitor.use_tool_id(tool, 'PicotooPet bounded startup stages')
        owns = True
        monitor.register_callback(tool, monitor.events.PY_START, on_start)
        monitor.register_callback(tool, monitor.events.LINE, on_line)
        emit(0)
        last_stage = 0
        active = True
        monitor.set_events(tool, monitor.events.PY_START)
    except Exception:
        if last_stage == 0:
            finish(92)
            raise SystemExit(75)
        cleanup()
        unavailable()
    try:
        result = body()
    except BaseException:
        if not terminal:
            active = False
            finish(93,running=False)
        raise
    else:
        if not terminal:
            active = False
            finish(93)
        return result
""";

    // LINE events precede execution of the line. The DLL loop's first return
    // is NOT loop/torch completion. No per-library name or frame data is recorded.
    internal const string InvokeMonitor="""
_prepared_bootstrap_observe(
    lambda: runpy.run_path(sys.argv[0],run_name='__main__'),
    {(source+r'\main.py','<module>',1):{240:1,242:4,254:5,258:6,266:7,268:20},
     (py+r'\Lib\mimetypes.py','init',387):{395:2,397:3,'phase':(1,4)},
     (source+r'\comfy\utils.py','<module>',1):{20:8,21:19,'phase':(7,20)},
     (packages+r'\torch\__init__.py','<module>',1):{280:9,281:16,431:17,434:18,'phase':(8,19)},
     (packages+r'\torch\__init__.py','_load_dll_libraries',161):{251:10,256:11,257:12,270:13,271:14,278:15,'phase':(9,16)}},
    20,65536)
""";

    internal static JsonObject Parse(string stderr,bool truncated)
    {
        var stages=new JsonArray();
        int? terminal=null,terminalTime=null,lastCount=null;
        var valid=!truncated;var previous=-1;var previousTime=-1;var previousCount=-1;var records=0;
        var ids=new HashSet<int>();
        if(valid)
        {
            var lines=stderr.Split('\n');
            for(var index=0;index<lines.Length;index++)
            {
                var line=lines[index];
                if(!line.Contains(Prefix,StringComparison.Ordinal))continue;
                // Exact full newline-terminated marker only. A marker-looking
                // ordinary line, trailing data or partial pipe is invalid evidence.
                if(index==lines.Length-1){valid=false;break;}
                if(line.EndsWith('\r'))line=line[..^1];
                var fields=line.Split(' ',StringSplitOptions.None);
                if(++records>MaximumRecords||fields.Length!=4||fields[0]!=Prefix
                    || !Number(fields[1],94,out var id)||!Number(fields[2],MaximumElapsedMs,out var elapsed)
                    || !Number(fields[3],MaximumCallbacks,out var count)||terminal is not null
                    || elapsed<previousTime||count<previousCount)
                {valid=false;break;}
                if(id is >=0 and <=20)
                {
                    if(id<=previous||!ids.Add(id)||(previous<0&&id!=0)||(id==0&&count!=0)||(id>0&&(count<=previousCount||count>=MaximumCallbacks)))
                    {valid=false;break;}
                    previous=id;
                    stages.Add(new JsonObject{["id"]=id,["elapsed_ms"]=elapsed,["callbacks"]=count});
                }
                else if(id is >=90 and <=94)
                {
                    if((id==94&&(previous!=-1||elapsed!=0||count!=0))||(id!=94&&previous<0)
                        ||(id==90&&previous!=20)||(id==91&&count!=MaximumCallbacks))
                    {valid=false;break;}
                    terminal=id;terminalTime=elapsed;
                }
                else {valid=false;break;}
                previousTime=elapsed;previousCount=count;lastCount=count;
            }
            if(records==0)valid=false;
        }
        if(!valid){stages.Clear();terminal=null;terminalTime=null;lastCount=null;}
        var complete=valid&&terminal==90&&RequiredStages.All(ids.Contains)&&ids.Contains(13)==ids.Contains(14);
        return new JsonObject{["schema"]="picotoopet.prepared-director-bootstrap-stage-progress/1",
            ["candidate_only"]=true,["diagnostic_only"]=true,["runtime_readiness_verified"]=false,["enrollment_allowed"]=false,
            ["render_or_post_allowed"]=false,["valid"]=valid,["complete"]=complete,["terminal_id"]=JsonValue.Create(terminal),
            ["terminal_elapsed_ms"]=JsonValue.Create(terminalTime),["callback_count"]=JsonValue.Create(lastCount),["stages"]=stages};
    }
    private static bool Number(string token,int max,out int value)
    {
        value=0;
        return token.Length is >=1 and <=9&&(token.Length==1||token[0]!='0')&&token.All(char.IsAsciiDigit)
            &&int.TryParse(token,NumberStyles.None,CultureInfo.InvariantCulture,out value)&&value<=max;
    }

    // Called only after the existing process/guard/pipe cleanup and marker decision.
    // Report I/O or parsing failure cannot modify the ownership result or v1 receipts.
    internal static async Task TryWriteAsync(string root,string stderr,bool truncated,Func<string,byte[],CancellationToken,Task> write)
    {
        try
        {
            var bytes=CanonicalJson.Serialize(Parse(stderr,truncated));
            if(bytes.Length>8192)return;
            await write(Path.Combine(root,Leaf),bytes,CancellationToken.None).ConfigureAwait(false);
        }
        catch(Exception error)when(error is not OutOfMemoryException and not StackOverflowException){}
    }
}
