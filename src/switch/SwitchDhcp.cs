using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Web.Script.Serialization;

sealed class SwitchDhcp : IDisposable {
    public sealed class ScopeConfig {
        public int vlan {get;set;}
        public int prefix {get;set;}
        public string server {get;set;}
        public string first {get;set;}
        public string last {get;set;}
        public Dictionary<string,string> reservations {get;set;}
    }
    public sealed class Config {
        public string identity {get;set;}
        public ScopeConfig[] scopes {get;set;}
    }
    sealed class State {
        public DhcpV4Scope Scope;
        public long RateWindow=-1;
        public int Requests;
    }
    readonly Dictionary<int,State> scopes=new Dictionary<int,State>();
    readonly FileStream ownership;
    readonly byte[] mac;

    internal int[] Vlans {get{return scopes.Keys.OrderBy(id=>id).ToArray();}}
    internal object[] Status(){
        var now=DateTime.UtcNow;
        return Vlans.Select(vlan=>scopes[vlan].Scope.Status(vlan,now)).ToArray();
    }

    public SwitchDhcp(string marker,int[] vlans) {
        string configPath=marker+".dhcp.json";
        SwitchDhcpPath.Check(configPath);
        const int maxConfig=4*1024*1024;
        var configInfo=new FileInfo(configPath);
        if(configInfo.Length>maxConfig)throw new IOException("dhcp-config-too-large");
        var config=new JavaScriptSerializer{MaxJsonLength=maxConfig,RecursionLimit=12}
            .Deserialize<Config>(File.ReadAllText(configPath));
        Guid identity;
        if(config==null||!Guid.TryParseExact(config.identity,"N",out identity)||identity==Guid.Empty||
            config.scopes==null||config.scopes.Length<1||config.scopes.Length>64)
            throw new IOException("dhcp-config-invalid");
        // Stable, locally administered MAC. The segment filters provide L2 isolation.
        mac=identity.ToByteArray().Take(6).ToArray();
        mac[0]=(byte)((mac[0]&0xfe)|2);
        string leaseDirectory=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(marker)),"dhcp-leases");
        SwitchDhcpPath.Check(leaseDirectory);
        Directory.CreateDirectory(leaseDirectory);
        string lockPath=Path.Combine(leaseDirectory,identity.ToString("N")+".lock");
        SwitchDhcpPath.Check(lockPath);
        ownership=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try{
            foreach(var item in config.scopes){
                if(item==null||!vlans.Contains(item.vlan)||scopes.ContainsKey(item.vlan))
                    throw new IOException("dhcp-scope-vlan-invalid");
                var fixedAddresses=(item.reservations??new Dictionary<string,string>())
                    .ToDictionary(pair=>pair.Key,pair=>IPAddress.Parse(pair.Value));
                scopes.Add(item.vlan,new State{Scope=new DhcpV4Scope(leaseDirectory,identity,item.vlan,
                    IPAddress.Parse(item.server),item.prefix,IPAddress.Parse(item.first),IPAddress.Parse(item.last),null,fixedAddresses)});
            }
        }catch{ownership.Dispose();throw;}
    }

    public void Dispose(){ownership.Dispose();}

    // LocalSwitch validates ingress and passes the Ethernet type offset for untagged or trunk frames.
    internal byte[] Frame(int vlan,byte[] frame,int etherType,long tick,out bool otherServer){
        otherServer=false;
        State state;
        if(!scopes.TryGetValue(vlan,out state))return null;
        int ip=etherType+2,protocol=U16(frame,etherType);
        if(protocol==0x0806)return Arp(state.Scope.ServerAddress,frame,ip);
        if(protocol!=0x0800||frame.Length-ip<20||frame[ip]>>4!=4||frame[ip+9]!=17)return null;
        int header=(frame[ip]&15)*4,total=U16(frame,ip+2);
        if(header<20||total<header+8||total>frame.Length-ip||(U16(frame,ip+6)&0x3fff)!=0||
            Checksum(frame,ip,header,0)!=0)return null;
        int udp=ip+header,from=U16(frame,udp),to=U16(frame,udp+2),length=U16(frame,udp+4);
        int payload=udp+8;
        if(length<249||length!=total-header||length>1480||U32(frame,payload+236)!=0x63825363)return null;
        if(U16(frame,udp+6)!=0&&Checksum(frame,udp,length,Sum(frame,ip+12,8)+17+length)!=0)return null;
        if(from==67&&to==68&&frame[payload]==2){otherServer=true;return null;}
        uint dest=U32(frame,ip+16);
        if(from!=68||to!=67||(dest!=UInt32.MaxValue&&dest!=state.Scope.ServerAddress))return null;
        if(state.RateWindow<0||((tick-state.RateWindow)&0xffffffffL)>=1000){state.RateWindow=tick;state.Requests=0;}
        if(state.Requests>=64)return null;
        state.Requests++;
        var request=new byte[length-8];
        Buffer.BlockCopy(frame,payload,request,0,request.Length);
        var source=frame.Skip(6).Take(6).ToArray();
        var reply=state.Scope.Handle(request,source,DateTime.UtcNow);
        if(reply==null)return null;
        uint destination=(reply[10]&0x80)!=0||reply[242]==6?UInt32.MaxValue:U32(reply,12);
        if(destination==0)destination=U32(reply,16);
        var output=new byte[42+reply.Length];
        if(destination==UInt32.MaxValue)for(int i=0;i<6;i++)output[i]=255;
        else Buffer.BlockCopy(source,0,output,0,6);
        Buffer.BlockCopy(mac,0,output,6,6);
        Put16(output,12,0x0800);
        output[14]=0x45;output[22]=64;output[23]=17;
        Put16(output,16,output.Length-14);
        Put32(output,26,state.Scope.ServerAddress);Put32(output,30,destination);
        Put16(output,24,Checksum(output,14,20,0));
        Put16(output,34,67);Put16(output,36,68);Put16(output,38,reply.Length+8);
        Buffer.BlockCopy(reply,0,output,42,reply.Length);
        // IPv4 permits a zero UDP checksum. Generate one for guest stacks that verify it.
        int checksum=Checksum(output,34,reply.Length+8,Sum(output,26,8)+17+reply.Length+8);
        Put16(output,40,checksum==0?65535:checksum);
        return output;
    }

    byte[] Arp(uint server,byte[] frame,int at){
        if(frame.Length-at<28||U16(frame,at)!=1||U16(frame,at+2)!=0x0800||
            frame[at+4]!=6||frame[at+5]!=4||U16(frame,at+6)!=1||U32(frame,at+24)!=server||
            !frame.Skip(6).Take(6).SequenceEqual(frame.Skip(at+8).Take(6)))return null;
        var reply=new byte[60];
        Buffer.BlockCopy(frame,6,reply,0,6);Buffer.BlockCopy(mac,0,reply,6,6);
        Put16(reply,12,0x0806);
        Buffer.BlockCopy(frame,at,reply,14,6);Put16(reply,20,2);
        Buffer.BlockCopy(mac,0,reply,22,6);Put32(reply,28,server);
        Buffer.BlockCopy(frame,at+8,reply,32,10);
        return reply;
    }
    static int U16(byte[] data,int at){return (data[at]<<8)|data[at+1];}
    static uint U32(byte[] data,int at){return ((uint)U16(data,at)<<16)|(uint)U16(data,at+2);}
    static void Put16(byte[] data,int at,int value){data[at]=(byte)(value>>8);data[at+1]=(byte)value;}
    static void Put32(byte[] data,int at,uint value){Put16(data,at,(int)(value>>16));Put16(data,at+2,(int)value);}
    static int Sum(byte[] data,int at,int size){
        int sum=0;
        for(int i=0;i+1<size;i+=2)sum+=U16(data,at+i);
        if((size&1)!=0)sum+=data[at+size-1]<<8;
        return sum;
    }
    static int Checksum(byte[] data,int at,int size,int seed){
        int sum=Sum(data,at,size)+seed;
        while(sum>65535)sum=(sum&65535)+(sum>>16);
        return (~sum)&65535;
    }
}
