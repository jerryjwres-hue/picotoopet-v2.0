// Hosted release fixture only. Never shipped or loaded by the product.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

public sealed class R7FixtureWitness : IDisposable {
    [StructLayout(LayoutKind.Sequential)]
    struct Info {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint="CreateFileW", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)]
    static extern SafeFileHandle OpenFile(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true, ExactSpelling=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out Info info);
    [DllImport("kernel32.dll", EntryPoint="GetFinalPathNameByHandleW", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)]
    static extern uint FinalPath(SafeFileHandle handle,StringBuilder result,uint size,uint flags);
    readonly List<SafeFileHandle> held=new List<SafeFileHandle>();
    public string LeafPath { get; private set; }
    R7FixtureWitness() { }
    string Pin(string input,bool directory,string expected) {
        // Real read/list participates in Windows sharing; metadata-only opens do not pin renames.
        // Share read/write for the existing verifier/WriteAllBytes but never delete or rename.
        uint access=directory ? 0x00000081u : 0x80000000u;
        var h=OpenFile(input,access,3,IntPtr.Zero,3,0x02000000u|0x00200000u,IntPtr.Zero);
        if(h.IsInvalid) { h.Dispose(); throw new IOException("R7_FIXTURE_HANDLE_FAILED: "+Path.GetFileName(input)); }
        held.Add(h);
        Info i; if(!GetFileInformationByHandle(h,out i) || (i.Attributes&0x400)!=0 || (((i.Attributes&0x10)!=0)!=directory) ||
            (!directory && i.Links!=1)) throw new IOException("R7_FIXTURE_LINK_OR_KIND_REFUSED");
        var buf=new StringBuilder(32768); uint n=FinalPath(h,buf,(uint)buf.Capacity,0);
        if(n==0 || n>=buf.Capacity) throw new IOException("R7_FIXTURE_CANONICAL_PATH_FAILED");
        string path=buf.ToString();
        if(!path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.Length<8 || path[5]!=':' || path[6]!='\\')
            throw new IOException("R7_FIXTURE_LOCAL_DRIVE_REQUIRED");
        path=path.Substring(4).TrimEnd('\\');
        if(expected!=null && !String.Equals(path,expected,StringComparison.OrdinalIgnoreCase))
            throw new IOException("R7_FIXTURE_CANONICAL_ROOT_MISMATCH: "+Path.GetFileName(expected));
        return path;
    }
    public static R7FixtureWitness Open(string temp,string mintedRoot,string actualData,string name,string version) {
        if(name!="normal" && name!="redirected-OneDrive") throw new IOException("R7_FIXTURE_NAME_REFUSED");
        if(version!="fixture-"+name+"-a" && version!="fixture-"+name+"-b") throw new IOException("R7_FIXTURE_VERSION_REFUSED");
        string id=Path.GetFileName(mintedRoot);
        if(id==null || !Regex.IsMatch(id,@"\Apicotoo-release-test-[0-9a-f]{32}\z")) throw new IOException("R7_FIXTURE_NONCE_REQUIRED");
        var w=new R7FixtureWitness();
        try {
            string canonicalTemp=w.Pin(temp,true,null);
            string p=w.Pin(mintedRoot,true,Path.Combine(canonicalTemp,id));
            foreach(string segment in new[]{ "fixtures",name,"data" })
                p=w.Pin(Path.Combine(p,segment),true,Path.Combine(p,segment));
            w.Pin(actualData,true,p); // Both paths are now canonicalized by exactly the same kernel API (including DOS 8.3 aliases).
            foreach(string segment in new[]{ "versions",version,"media-native" })
                p=w.Pin(Path.Combine(p,segment),true,Path.Combine(p,segment));
            string leaf=Path.Combine(p,"PicotooPet.LocalEditorialMedia.v1.dll");
            w.LeafPath=w.Pin(leaf,false,leaf);
            return w;
        } catch { w.Dispose(); throw; }
    }
    public void Dispose() { for(int i=held.Count-1;i>=0;i--) held[i].Dispose(); held.Clear(); }
}
