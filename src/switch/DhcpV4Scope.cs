using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;

// Handles direct BOOTP/DHCP payloads for one switch network or one VLAN.
sealed class DhcpV4Scope {
    const int BootpLength=240, MaxPayload=1472, MaxEntries=1024;
    const int OfferSeconds=60, LeaseSeconds=3600, DeclineSeconds=600;
    const byte Discover=1, Offer=2, Request=3, Decline=4, Ack=5, Nak=6, Release=7;
    readonly object gate=new object();
    readonly Dictionary<uint,Binding> bindings=new Dictionary<uint,Binding>();
    readonly HashSet<uint> excluded;
    readonly Dictionary<string,uint> reservations;
    readonly HashSet<uint> reserved;
    readonly uint subnet, mask, server, first, last;
    readonly string leaseFile;

    sealed class Binding {
        public readonly string Mac;
        public readonly DateTime Until;
        public readonly bool Offered;
        public Binding(string mac,DateTime until,bool offered=false){Mac=mac;Until=until;Offered=offered;}
    }
    sealed class Packet {
        public string Mac;
        public byte Type;
        public uint Current;
        public uint? Requested, Server;
    }

    public DhcpV4Scope(string leaseDirectory,Guid network,int vlan,IPAddress serverAddress,int prefix,
        IPAddress firstAddress,IPAddress lastAddress,IEnumerable<IPAddress> exclusions,
        IDictionary<string,IPAddress> fixedAddresses=null) {
        if(network==Guid.Empty||vlan<0||vlan>4094)throw new ArgumentException("Invalid DHCP scope identity.");
        if(prefix<1||prefix>30)throw new ArgumentOutOfRangeException("prefix");
        server=Address(serverAddress);first=Address(firstAddress);last=Address(lastAddress);
        mask=UInt32.MaxValue<<(32-prefix);subnet=server&mask;
        uint broadcast=subnet|~mask;
        if(server==subnet||server==broadcast||first<=subnet||last>=broadcast||first>last)
            throw new ArgumentException("Invalid DHCP address range.");
        var excludedAddresses=(exclusions??Enumerable.Empty<IPAddress>()).Take(MaxEntries+2).Select(Address).ToArray();
        excluded=new HashSet<uint>(excludedAddresses){server};
        if(excludedAddresses.Length>MaxEntries+1||excluded.Any(ip=>ip<=subnet||ip>=broadcast))
            throw new ArgumentException("Invalid DHCP exclusions.");
        reservations=new Dictionary<string,uint>(StringComparer.Ordinal);
        reserved=new HashSet<uint>();
        if(fixedAddresses!=null){
            if(fixedAddresses.Count>MaxEntries)throw new ArgumentException("Too many DHCP reservations.");
            foreach(var pair in fixedAddresses){
                string mac=pair.Key.Replace(":","").ToUpperInvariant();
                uint ip=Address(pair.Value);
                if(mac.Length!=12||!ValidStoredMac(mac)||mac=="000000000000"||
                    (Convert.ToByte(mac.Substring(0,2),16)&1)!=0||
                    ip<=subnet||ip>=broadcast||excluded.Contains(ip)||!reserved.Add(ip)||reservations.ContainsKey(mac))
                    throw new ArgumentException("Invalid DHCP reservation.");
                reservations.Add(mac,ip);
            }
        }
        Directory.CreateDirectory(leaseDirectory);
        leaseFile=Path.Combine(leaseDirectory,network.ToString("N")+"-"+vlan.ToString(CultureInfo.InvariantCulture)+".leases");
        SwitchDhcpPath.Check(leaseFile);
        Restore();
    }

    // ethernetSource is the validated source of the frame on the selected VLAN.
    public byte[] Handle(byte[] payload,byte[] ethernetSource,DateTime now) {
        var incoming=Parse(payload,ethernetSource);
        if(incoming==null)return null;
        lock(gate){
            foreach(var expired in bindings.Where(pair=>pair.Value.Until<=now).Select(pair=>pair.Key).ToArray())
                bindings.Remove(expired);
            switch(incoming.Type){
                case Discover: return DiscoverAddress(payload,incoming,now);
                case Request: return RequestAddress(payload,incoming,now);
                case Decline:
                    if(incoming.Server==server&&incoming.Current==0&&incoming.Requested.HasValue&&Owns(incoming.Requested.Value,incoming.Mac))
                        Commit(incoming.Requested.Value,new Binding(null,now.AddSeconds(DeclineSeconds)));
                    return null;
                case Release:
                    if(incoming.Server==server&&!incoming.Requested.HasValue&&IsLeasedTo(incoming.Current,incoming.Mac))
                        Commit(incoming.Current,null);
                    return null;
                default: return null;
            }
        }
    }

    byte[] DiscoverAddress(byte[] payload,Packet incoming,DateTime now) {
        if(incoming.Current!=0||incoming.Server.HasValue)return null;
        uint ip=bindings.Where(pair=>pair.Value.Mac==incoming.Mac).Select(pair=>pair.Key).FirstOrDefault();
        if(ip==0){
            if(bindings.Count>=MaxEntries)return null;
            if(reservations.TryGetValue(incoming.Mac,out ip)){
                if(bindings.ContainsKey(ip))return null;
            }
            else if(incoming.Requested.HasValue&&Available(incoming.Requested.Value))ip=incoming.Requested.Value;
            else{
                ip=first;
                while(!Available(ip)){
                    if(ip==last)return null;
                    ip++;
                }
            }
        }
        if(!IsLeasedTo(ip,incoming.Mac))bindings[ip]=new Binding(incoming.Mac,now.AddSeconds(OfferSeconds),true);
        return Reply(payload,Offer,ip);
    }

    byte[] RequestAddress(byte[] payload,Packet incoming,DateTime now) {
        bool selecting=incoming.Server.HasValue;
        bool renewing=incoming.Current!=0;
        if(selecting&&incoming.Server!=server)return null;
        if((selecting&&renewing)||renewing==incoming.Requested.HasValue)return null;
        uint ip=renewing?incoming.Current:incoming.Requested.Value;
        if((ip&mask)!=subnet||!Eligible(ip,incoming.Mac))return Reply(payload,Nak,0);
        if(!Owns(ip,incoming.Mac)){
            // INIT-REBOOT for an unknown client on this subnet is left unanswered.
            return selecting||bindings.Values.Any(row=>row.Mac==incoming.Mac&&!row.Offered)
                ?Reply(payload,Nak,0):null;
        }
        if(!selecting&&!IsLeasedTo(ip,incoming.Mac))return null;
        Commit(ip,new Binding(incoming.Mac,now.AddSeconds(LeaseSeconds)));
        return Reply(payload,Ack,ip);
    }

    internal uint ServerAddress{get{return server;}}
    internal object Status(int vlan,DateTime now){
        lock(gate){
            int leased=0,offered=0,declined=0;
            foreach(var row in bindings.Values){
                if(row.Until<=now)continue;
                if(row.Mac==null)declined++;
                else if(row.Offered)offered++;
                else leased++;
            }
            // Keep the pipe response bounded even with 64 DHCP scopes.
            var addresses=bindings.Where(x=>x.Value.Until>now&&x.Value.Mac!=null&&!x.Value.Offered)
                .Take(6).Select(x=>new{mac=x.Value.Mac,ip=String.Join(".",x.Key>>24,(x.Key>>16)&255,(x.Key>>8)&255,x.Key&255)}).ToArray();
            return new{vlan,leased,offered,declined,addresses};
        }
    }
    bool InPool(uint ip){return ip>=first&&ip<=last&&!excluded.Contains(ip)&&!reserved.Contains(ip);}
    bool Eligible(uint ip,string mac){
        uint fixedIp;
        return mac==null?InPool(ip)||reserved.Contains(ip):
            reservations.TryGetValue(mac,out fixedIp)?fixedIp==ip:InPool(ip);
    }
    bool Available(uint ip){return InPool(ip)&&!bindings.ContainsKey(ip);}
    bool Owns(uint ip,string mac){Binding row;return bindings.TryGetValue(ip,out row)&&row.Mac==mac;}
    bool IsLeasedTo(uint ip,string mac){return Owns(ip,mac)&&!bindings[ip].Offered;}

    void Commit(uint ip,Binding next) {
        SwitchDhcpPath.Check(leaseFile);
        // Publish the durable table before acknowledging an allocation or mutation.
        var durable=bindings.Where(pair=>pair.Key!=ip&&!pair.Value.Offered).ToList();
        if(next!=null)durable.Add(new KeyValuePair<uint,Binding>(ip,next));
        string temporary=leaseFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            File.WriteAllLines(temporary,durable.OrderBy(row=>row.Key).Select(row=>String.Format(
                CultureInfo.InvariantCulture,"{0:X8} {1} {2}",row.Key,row.Value.Mac??"-",row.Value.Until.Ticks)));
            if(File.Exists(leaseFile))File.Replace(temporary,leaseFile,null);
            else File.Move(temporary,leaseFile);
        }finally{if(File.Exists(temporary))File.Delete(temporary);}
        if(next==null)bindings.Remove(ip);else bindings[ip]=next;
    }

    void Restore() {
        var info=new FileInfo(leaseFile);
        if(!info.Exists)return;
        if(info.Length>MaxEntries*48)throw new InvalidDataException("DHCP lease table is too large.");
        var owners=new HashSet<string>();
        var now=DateTime.UtcNow;
        foreach(string row in File.ReadLines(leaseFile)){
            string[] columns=row.Split(' ');
            uint ip;long ticks;
            if(columns.Length!=3||!UInt32.TryParse(columns[0],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out ip)
                ||!Int64.TryParse(columns[2],NumberStyles.None,CultureInfo.InvariantCulture,out ticks)
                ||ticks>DateTime.MaxValue.Ticks||ticks<0||!ValidStoredMac(columns[1]))
                throw new InvalidDataException("Malformed DHCP lease table.");
            string mac=columns[1]=="-"?null:columns[1];
            if(ticks<=now.Ticks||!Eligible(ip,mac))continue;
            if(bindings.Count>=MaxEntries||bindings.ContainsKey(ip)||(mac!=null&&!owners.Add(mac)))
                throw new InvalidDataException("Invalid DHCP lease table.");
            bindings.Add(ip,new Binding(mac,new DateTime(ticks,DateTimeKind.Utc)));
        }
    }

    static bool ValidStoredMac(string mac){
        return mac=="-"||mac.Length==12&&mac.All(ch=>ch>='0'&&ch<='9'||ch>='A'&&ch<='F');
    }

    static Packet Parse(byte[] data,byte[] source) {
        if(data==null||data.Length<=BootpLength||data.Length>MaxPayload||source==null||source.Length!=6
            ||data[0]!=1||data[1]!=1||data[2]!=6||data[3]!=0||Read(data,24)!=0
            ||Read(data,236)!=0x63825363||(source[0]&1)!=0||source.All(value=>value==0))
            return null;
        for(int i=0;i<source.Length;i++)if(source[i]!=data[28+i])return null;
        var packet=new Packet{Mac=BitConverter.ToString(source).Replace("-",""),Current=Read(data,12)};
        int pos=BootpLength;
        while(pos<data.Length){
            int code=data[pos++];
            if(code==0)continue;
            if(code==255)return packet.Type==0?null:packet;
            if(pos>=data.Length)return null;
            int length=data[pos++];
            if(length>data.Length-pos)return null;
            switch(code){
                case 53:
                    if(length!=1||packet.Type!=0||data[pos]==0)return null;
                    packet.Type=data[pos];
                    break;
                case 50:
                    if(length!=4||packet.Requested.HasValue)return null;
                    packet.Requested=Read(data,pos);
                    break;
                case 54:
                    if(length!=4||packet.Server.HasValue)return null;
                    packet.Server=Read(data,pos);
                    break;
            }
            pos+=length;
        }
        return null;
    }

    byte[] Reply(byte[] request,byte type,uint ip) {
        var data=new byte[300];
        data[0]=2;data[1]=1;data[2]=6;
        Array.Copy(request,4,data,4,8); // Transaction ID, seconds and flags.
        Array.Copy(request,28,data,28,6);
        if(type==Ack)Write(data,12,Read(request,12));
        Write(data,16,ip);
        Write(data,236,0x63825363);
        data[240]=53;data[241]=1;data[242]=type;
        int pos=Option(data,243,54,server);
        if(type!=Nak){
            pos=Option(data,pos,51,LeaseSeconds);
            pos=Option(data,pos,1,mask);
        }
        data[pos]=255;
        return data;
    }

    static int Option(byte[] data,int pos,byte tag,uint value){
        data[pos]=tag;data[pos+1]=4;Write(data,pos+2,value);return pos+6;
    }
    static uint Address(IPAddress address){
        byte[] bytes=address.GetAddressBytes();
        if(bytes.Length!=4)throw new ArgumentException("Expected IPv4 address.");
        return Read(bytes,0);
    }
    static uint Read(byte[] data,int pos){
        return ((uint)data[pos]<<24)|((uint)data[pos+1]<<16)|((uint)data[pos+2]<<8)|data[pos+3];
    }
    static void Write(byte[] data,int pos,uint value){
        for(int index=3;index>=0;index--){data[pos+index]=(byte)value;value>>=8;}
    }
}

static class SwitchDhcpPath {
    internal static void Check(string path){
        for(string current=Path.GetFullPath(path);current!=null;current=Path.GetDirectoryName(current)){
            FileAttributes attributes;
            try{attributes=File.GetAttributes(current);}
            catch(FileNotFoundException){continue;}
            catch(DirectoryNotFoundException){continue;}
            if((attributes&FileAttributes.ReparsePoint)!=0)throw new IOException("dhcp-reparse-point");
        }
    }
}
