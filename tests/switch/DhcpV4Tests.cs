using System;
using System.IO;
using System.Linq;
using System.Net;

static class DhcpV4Tests {
    const uint Server=0x0a220001, First=0x0a22000a, Last=0x0a22000c;
    static readonly byte[] A={2,0,0,0,0,1}, B={2,0,0,0,0,2}, C={2,0,0,0,0,3};
    static readonly Guid Network=Guid.NewGuid();
    static readonly DateTime Now=DateTime.UtcNow;
    static IPAddress Ip(uint value){return IPAddress.Parse(String.Format("{0}.{1}.{2}.{3}",value>>24,(value>>16)&255,(value>>8)&255,value&255));}
    static void Check(bool success,string label){if(!success)throw new Exception(label);}
    static void Write(byte[] data,int at,uint value){for(int i=3;i>=0;i--){data[at+i]=(byte)value;value>>=8;}}
    static byte[] Packet(byte type,byte[] mac,uint? ip=null,uint? server=null,uint current=0){
        var data=new byte[300];data[0]=1;data[1]=1;data[2]=6;data[7]=19;mac.CopyTo(data,28);
        Write(data,12,current);Write(data,236,0x63825363);
        data[240]=53;data[241]=1;data[242]=type;int at=243;
        if(ip.HasValue){data[at++]=50;data[at++]=4;Write(data,at,ip.Value);at+=4;}
        if(server.HasValue){data[at++]=54;data[at++]=4;Write(data,at,server.Value);at+=4;}
        data[at]=255;return data;
    }
    static void Reply(byte[] data,int type,uint ip,string label){
        Check(data!=null&&data[0]==2&&data[7]==19&&data[242]==type&&data[19]==(byte)ip,label);
    }
    static DhcpV4Scope Scope(string root,int vlan,Guid? network=null){
        return new DhcpV4Scope(root,network??Network,vlan,Ip(Server),24,Ip(First),Ip(Last),new[]{Ip(First+1)});
    }
    static void Main(){
        string root=Path.Combine(Path.GetTempPath(),"qemum-dhcp-test-"+Guid.NewGuid().ToString("N"));
        try{
            var scope=Scope(root,10);
            Reply(scope.Handle(Packet(1,A,First+1),A,Now),2,First,"reserved address must be skipped");
            Check(!Directory.EnumerateFiles(root).Any(),"offers must not be persisted");
            Check(scope.Handle(Packet(3,A,First,Server+1),A,Now)==null,"other server");
            Reply(scope.Handle(Packet(3,B,First,Server),B,Now),6,0,"cannot take another offer");
            Reply(scope.Handle(Packet(3,A,First,Server),A,Now),5,First,"lease ACK");
            scope=Scope(root,10);
            Reply(scope.Handle(Packet(3,A,current:First),A,Now.AddMinutes(2)),5,First,"renew persisted lease");
            Reply(Scope(root,20).Handle(Packet(1,B),B,Now),2,First,"VLAN isolation");
            Reply(Scope(root,10,Guid.NewGuid()).Handle(Packet(1,B),B,Now),2,First,"network isolation");
            Reply(scope.Handle(Packet(1,B),B,Now),2,Last,"second offer");
            Check(scope.Handle(Packet(1,C),C,Now)==null,"pool exhaustion");
            scope.Handle(Packet(4,B,Last,Server),B,Now);
            scope=Scope(root,10);
            Check(scope.Handle(Packet(1,C),C,Now.AddMinutes(5))==null,"persisted decline quarantine");
            var later=Now.AddMinutes(11);
            Reply(scope.Handle(Packet(1,C),C,later),2,Last,"decline expiry");
            scope.Handle(Packet(7,B,server:Server,current:First),B,later);
            Check(scope.Handle(Packet(1,B),B,later)==null,"another client's release");
            scope.Handle(Packet(7,A,server:Server,current:First),A,later);
            Reply(scope.Handle(Packet(1,B),B,later),2,First,"released lease");
            Check(scope.Handle(Packet(1,A),B,later)==null,"mismatched frame MAC");
            Check(scope.Handle(Packet(1,A).Take(243).ToArray(),A,later)==null,"missing option end");
            var corrupt=Packet(1,A);corrupt[241]=255;
            Check(scope.Handle(corrupt,A,later)==null,"invalid option length");
            Check(scope.Handle(new byte[1473],A,later)==null,"oversize");
            Reply(scope.Handle(Packet(3,C,current:0x0a230001),C,later),6,0,"out-of-scope renewal");
            Check(scope.Handle(Packet(3,B,Last),B,later)==null,"unknown INIT-REBOOT");
            Reply(scope.Handle(Packet(1,A),A,Now.AddMinutes(13)),2,First,"expired offers");
            Console.WriteLine("PASS DHCPv4 allocation, renewal, persistence, release, decline, isolation and malformed packets");
        }finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}
