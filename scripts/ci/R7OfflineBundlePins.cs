// Hosted package inspection only. No Assembly.Load, native DLL load, app launch or extraction.
// .NET 10 single-file v6 layout: dotnet/runtime v10.0.0, Bundler.cs + Manifest.cs + FileEntry.cs.
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

public static class R7OfflineBundlePins {
    static void Need(bool condition) {
        if (!condition) throw new InvalidDataException("R7_BUNDLED_ENTRY_ASSEMBLY_RECEIPT_INVALID");
    }
    static string Text(BinaryReader r) {
        int n = r.Read7BitEncodedInt();
        Need(n > 0 && n <= 2048);
        byte[] bytes = r.ReadBytes(n);
        Need(bytes.Length == n);
        return new UTF8Encoding(false,true).GetString(bytes);
    }
    public static void Verify(string path, string sha, string decimalSize) {
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var br = new BinaryReader(f, Encoding.UTF8, true)) {
            Need(f.Length >= 262144 && f.Length < 1536L * 1024 * 1024);
            // The self-contained .NET 10 Windows host is ~10 MB; #759 marker occurs beyond 8 MB.
            byte[] prefix=br.ReadBytes(64*1024);
            Need(prefix.Length==64*1024 && prefix[0]==77 && prefix[1]==90);
            int peOff=BitConverter.ToInt32(prefix,60);
            Need(peOff>=64 && peOff+24<32768 && BitConverter.ToUInt32(prefix,peOff)==0x4550);
            int sections=BitConverter.ToUInt16(prefix,peOff+6), optional=BitConverter.ToUInt16(prefix,peOff+20);
            int table=peOff+24+optional; Need(sections>0 && sections<128 && table+sections*40<prefix.Length);
            long extent=0;
            for(int i=0;i<sections;i++){
                long bytes=BitConverter.ToUInt32(prefix,table+i*40+16), ptr=BitConverter.ToUInt32(prefix,table+i*40+20);
                if(bytes!=0) extent=Math.Max(extent,ptr+bytes);
            }
            Need(extent>=65536 && extent<=32L*1024*1024 && extent<f.Length);
            f.Position=0;
            byte[] first=br.ReadBytes((int)extent);
            byte[] marker=Convert.FromHexString("8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae");
            int at=-1;
            // Only inspect the fixed apphost prefix. Magic in later embedded assemblies is not an alternate header.
            for(int i=8;i<=first.Length-marker.Length;i++) {
                bool equal=true;
                for(int j=0;j<marker.Length;j++) if(first[i+j]!=marker[j]) {equal=false;break;}
                if(equal) { Need(at==-1); at=i; }
            }
            Need(at>=8);
            long header=BitConverter.ToInt64(first,at-8);
            Need(header>=extent && header<f.Length-52);
            f.Position=header;
            Need(br.ReadUInt32()==6 && br.ReadUInt32()==0);
            int count=br.ReadInt32(); Need(count>1 && count<4096);
            Text(br); f.Seek(40,SeekOrigin.Current);
            long start=-1,entrySize=-1;
            for(int j=0;j<count;j++){
                long off=br.ReadInt64(), len=br.ReadInt64(), compressed=br.ReadInt64();
                int kind=br.ReadByte(); string name=Text(br);
                Need(off>=0 && len>=0 && compressed>=0 && off<=header &&
                    (compressed==0 ? len : compressed)<=header-off);
                if(String.Equals(name,"Picotoo Pet AI.dll", StringComparison.OrdinalIgnoreCase)) {
                    Need(start==-1 && name=="Picotoo Pet AI.dll" && kind==1 && compressed==0 &&
                        len>0 && len<=128L*1024*1024);
                    start=off;entrySize=len;
                }
            }
            Need(start>=0);
            f.Position=start; byte[] assembly=br.ReadBytes((int)entrySize);
            Need(assembly.Length==entrySize);
            using(var pe=new PEReader(new MemoryStream(assembly,false))) {
                var md=pe.GetMetadataReader(); var def=md.GetAssemblyDefinition();
                Need(md.GetString(def.Name)=="Picotoo Pet AI");
                int shas=0, sizes=0;
                foreach(var attr in def.GetCustomAttributes()) {
                    var a=md.GetCustomAttribute(attr);
                    if(a.Constructor.Kind!=HandleKind.MemberReference) continue;
                    var ctor=md.GetMemberReference((MemberReferenceHandle)a.Constructor);
                    if(ctor.Parent.Kind!=HandleKind.TypeReference) continue;
                    var t=md.GetTypeReference((TypeReferenceHandle)ctor.Parent);
                    if(md.GetString(t.Namespace)!="System.Reflection" || md.GetString(t.Name)!="AssemblyMetadataAttribute") continue;
                    var value=md.GetBlobReader(a.Value);
                    Need(md.GetString(ctor.Name)==".ctor" && value.ReadUInt16()==1);
                    string k=value.ReadSerializedString(), v=value.ReadSerializedString();
                    if(k=="LocalEditorialNativeSha256"){ Need(v==sha); shas++; }
                    if(k=="LocalEditorialNativeByteCount"){ Need(v==decimalSize); sizes++; }
                }
                Need(shas==1 && sizes==1);
            }
        }
    }
}
