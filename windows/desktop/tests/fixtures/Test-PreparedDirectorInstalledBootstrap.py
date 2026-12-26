"""Exact hosted CPython fixture of the reviewed first-party installed profile bootstrap.
No renderer, actual installed runtime, models, device, network or private project."""
import json
import os
from pathlib import Path
import re
import stat
import struct
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor

def require(condition, reason):
    if not condition:
        raise AssertionError(reason)

def main():
    require(os.environ.get("CI")=="true" and os.environ.get("GITHUB_ACTIONS")=="true"
            and os.environ.get("RUNNER_ENVIRONMENT")=="github-hosted" and os.environ.get("RUNNER_OS")=="Windows"
            and os.environ.get("GITHUB_REPOSITORY")=="jerryjwres-hue/picotoopet-v2.0"
            and os.environ.get("GITHUB_EVENT_NAME")=="workflow_dispatch"
            and sys.version_info[:3]==(3,13,12),"exact hosted CPython fixture only")
    root=Path(__file__).resolve().parents[4]
    code_file=root/"windows/desktop/src/PicotooPet.Desktop/Services/ProductionReference/PreparedDirectorRuntimeSnapshot.cs"
    raw=code_file.read_text(encoding="utf-8")
    match=re.search(r'internal const string InstalledBootstrap\s*=\s*"""\r?\n(.*?)\r?\n""";',raw,re.DOTALL)
    require(match is not None,"PREPARED_DIRECTOR_INSTALLED_BOOTSTRAP_RED: exact bootstrap absent")
    bootstrap=match.group(1)
    py=Path(sys.executable).parent
    gui=py/"pythonw.exe"
    gui_info=gui.lstat()
    require(stat.S_ISREG(gui_info.st_mode) and not (gui_info.st_file_attributes&stat.FILE_ATTRIBUTE_REPARSE_POINT),
            "exact hosted GUI companion image is ordinary")
    with gui.open("rb") as image:
        require(image.read(2)==b"MZ","actual GUI interpreter DOS header")
        image.seek(0x3c);offset=struct.unpack("<I",image.read(4))[0]
        require(64<=offset<=gui_info.st_size-94,"actual GUI interpreter PE offset")
        image.seek(offset);require(image.read(6)==b"PE\0\0\x64\x86","actual GUI interpreter AMD64 PE")
        image.seek(offset+22);require(not (struct.unpack("<H",image.read(2))[0]&0x2000),"actual GUI executable not DLL")
        image.seek(offset+24);require(struct.unpack("<H",image.read(2))[0]==0x20b,"actual GUI PE32+")
        image.seek(offset+24+16);require(struct.unpack("<I",image.read(4))[0]>0,"actual GUI PE entrypoint")
        image.seek(offset+24+68);require(struct.unpack("<H",image.read(2))[0]==2,"actual Windows GUI subsystem")
    with tempfile.TemporaryDirectory(prefix="installed-bootstrap-fixture-") as tmp:
        run=Path(tmp)
        source=run/"ComfyUI";primary=source/".venv"/"Lib"/"site-packages"
        primary.mkdir(parents=True)
        (run/"cache"/"pycache").mkdir(parents=True)
        (primary/"synthetic_precedence.py").write_text("LABEL='selected-primary'\n",encoding="utf-8")
        (source/"synthetic_collision.py").write_text("LABEL='source-wins'\n",encoding="utf-8")
        (primary/"synthetic_collision.py").write_text("LABEL='primary-must-not-win'\n",encoding="utf-8")
        # An adjacent unapproved executable startup hook must never execute.
        hook=run/"unexpected-hook"
        (primary/"unadmitted.pth").write_text("import pathlib; pathlib.Path("+repr(str(hook))+").write_text('bad')\n",encoding="utf-8")
        sentinel=run/"body-marker"
        expected=[str(source),str(primary),str(py/"DLLs"),str(py/"Lib"),str(py)]
        (source/"main.py").write_text(
            "import sys, pathlib, time\n"
            "assert sys.path == "+repr(expected)+"\n"
            "assert 'site' not in sys.modules and sys.dont_write_bytecode\n"
            "import synthetic_precedence as selected\n"
            "import synthetic_collision as collision\n"
            "assert collision.LABEL == 'source-wins'\n"
            "assert collision.__file__ == "+repr(str(source/"synthetic_collision.py"))+"\n"
            "assert selected.LABEL == 'selected-primary'\n"
            "assert selected.__file__ == "+repr(str(primary/"synthetic_precedence.py"))+"\n"
            "assert pathlib.Path.cwd() == pathlib.Path("+repr(str(source))+")\n"
            "pathlib.Path("+repr(str(sentinel))+").write_text('body')\n"
            "print('INSTALLED_FIXTURE_BODY',flush=True)\n"
            "end=time.monotonic()+5\n"
            "while not pathlib.Path("+repr(str(run/"python-module-observation.json"))+").is_file():\n"
            "    assert time.monotonic()<end\n"
            "    time.sleep(.02)\n",encoding="utf-8")
        env={"SystemRoot":os.environ["SystemRoot"],"WINDIR":os.environ["WINDIR"],
             "PATH":str(Path(os.environ["SystemRoot"])/"System32"),
             "USERPROFILE":str(run),"APPDATA":str(run),"LOCALAPPDATA":str(run),"TEMP":str(run),"TMP":str(run)}
        with subprocess.Popen([str(gui),"-I","-S","-B","-c",bootstrap,str(py),str(source),str(primary),str(run)],
                              cwd=source,env=env,stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                              text=True,encoding="utf-8",creationflags=subprocess.CREATE_NO_WINDOW) as child:
            with ThreadPoolExecutor(max_workers=1) as reader:
                try:
                    waiting=reader.submit(child.stdout.readline).result(timeout=10)
                    require(waiting=="PREPARED_DIRECTOR_RUNTIME_WAITING\n","actual exact WAIT before source")
                    require(not sentinel.exists() and not hook.exists(),"no module/hook before G")
                    child.stdin.write("G");child.stdin.flush()
                    body=reader.submit(child.stdout.readline).result(timeout=10)
                    require(body=="INSTALLED_FIXTURE_BODY\n" and sentinel.read_text()=="body","actual approved source/primary post-G")
                    child.stdin.write("M");child.stdin.flush()
                    out,err=child.communicate(timeout=10)
                    require(child.returncode==0 and out=="" and err=="" and not hook.exists(),"unchanged benign exit and no pth")
                finally:
                    if child.poll() is None:
                        child.kill();child.wait(timeout=5)
        report=json.loads((run/"python-module-observation.json").read_text(encoding="ascii"))
        require(report["path"]==expected and report["site_loaded"] is False and report["dont_write_bytecode"] is True,
                "actual exact ordered path/absent site")
        require(report["pycache_prefix"]==str(run/"cache"/"pycache"),"private bytecode prefix")
        rows=[x for x in report["modules"] if x["name"]=="synthetic_precedence"]
        require(len(rows)==1 and rows[0]["file"]==str(primary/"synthetic_precedence.py"),
                "actual selected primary module origin")
        rows=[x for x in report["modules"] if x["name"]=="synthetic_collision"]
        require(len(rows)==1 and rows[0]["file"]==str(source/"synthetic_collision.py"),
                "actual source-first collision origin")
    print("PREPARED_DIRECTOR_INSTALLED_BOOTSTRAP=PASS; EXACT_HOSTED_PYTHONW_3_13_12; WINDOWS_GUI; SYNTHETIC_NO_RUNTIME")
    return 0

if __name__=="__main__":
    raise SystemExit(main())
