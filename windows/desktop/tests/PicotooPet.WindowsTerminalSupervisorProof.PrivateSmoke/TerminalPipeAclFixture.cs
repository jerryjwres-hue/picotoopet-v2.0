using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;

// Only synthetic SIDs/descriptors; no process/token/pipe/ownership lookup.
internal static class TerminalPipeAclFixture
{
    internal static void Run(Type type)
    {
        if(!OperatingSystem.IsWindows())throw new InvalidOperationException("TERMINAL_PIPE_ACL_WINDOWS_FIXTURE");
        var method=type.GetMethod("Matches",BindingFlags.Static|BindingFlags.NonPublic)!;
        var user=new SecurityIdentifier(Convert.FromHexString("010500000000000515000000010000000200000003000000E9030000"),0);
        var foreign=new SecurityIdentifier(Convert.FromHexString("010500000000000515000000010000000200000003000000EA030000"),0);
        const int all=0x001F01FF;
        const ControlFlags required=ControlFlags.SelfRelative|ControlFlags.DiscretionaryAclPresent|ControlFlags.DiscretionaryAclProtected;
        CommonAce Allow(SecurityIdentifier sid,int rights=all,AceFlags flags=AceFlags.None,bool callback=false)=>
            new(flags,AceQualifier.AccessAllowed,rights,sid,callback,callback?new byte[]{1,2,3,4}:null);
        byte[] Descriptor(SecurityIdentifier owner,ControlFlags flags,params GenericAce[]? aces)
        {
            RawAcl? acl=null;
            if(aces is not null)
            {
                acl=new RawAcl(aces.Any(ace=>ace is ObjectAce)?GenericAcl.AclRevisionDS:GenericAcl.AclRevision,aces.Length);
                for(var i=0;i<aces.Length;i++)acl.InsertAce(i,aces[i]);
            }
            var sd=new RawSecurityDescriptor(flags,owner,null,null,acl);
            var result=new byte[sd.BinaryLength];sd.GetBinaryForm(result,0);return result;
        }
        bool Match(byte[] bytes)=>(bool)method.Invoke(null,new object[]{bytes,user})!;
        var valid=Descriptor(user,required,Allow(user));
        if(!Match(valid))throw new InvalidOperationException("TERMINAL_PIPE_ACL_EXACT_USER_REJECTED");
        var missingSelfRelative=(byte[])valid.Clone();missingSelfRelative[3]&=0x7F;
        var missingDaclPresent=(byte[])valid.Clone();missingDaclPresent[2]&=0xFB;
        var junk=(byte[])valid.Clone();junk[16]=0xFF;junk[17]=0xFF;junk[18]=0xFF;junk[19]=0x7F;
        byte[][] rejects=[
            Descriptor(foreign,required,Allow(user)),
            Descriptor(user,required,Allow(foreign)),
            Descriptor(user,required,Allow(user),Allow(foreign)),
            Descriptor(user,required,Allow(user),Allow(user)),
            Descriptor(user,required,Allow(user,all,AceFlags.Inherited)),
            Descriptor(user,required,Allow(user,all,AceFlags.ObjectInherit)),
            Descriptor(user,required,Allow(user,all,AceFlags.None,true)),
            Descriptor(user,required,new CommonAce(AceFlags.None,AceQualifier.AccessDenied,all,user,false,null)),
            Descriptor(user,required,new ObjectAce(AceFlags.None,AceQualifier.AccessAllowed,all,user,
                ObjectAceFlags.ObjectAceTypePresent,new Guid("00000000-0000-0000-0000-000000000001"),Guid.Empty,false,null)),
            Descriptor(user,required,Allow(user,0x120089)),
            Descriptor(user,required,Allow(user,0x10000000)),
            Descriptor(user,required,Allow(user,all|0x01000000)),
            Descriptor(user,required&~ControlFlags.DiscretionaryAclProtected,Allow(user)),
            Descriptor(user,required|ControlFlags.DiscretionaryAclDefaulted,Allow(user)),
            Descriptor(user,required,null),
            Descriptor(user,required),
            missingSelfRelative,missingDaclPresent,junk,valid[..^1],[..valid,0],new byte[4097],Array.Empty<byte>()
        ];
        foreach(var bad in rejects)
            if(Match(bad))throw new InvalidOperationException("TERMINAL_PIPE_ACL_UNSAFE_ACCEPTED");
        Console.WriteLine("TERMINAL_PIPE_ACL_POLICY=PASS; RAW_SYNTHETIC; EXACT_TOKEN_USER; NO_NATIVE");
    }
}
