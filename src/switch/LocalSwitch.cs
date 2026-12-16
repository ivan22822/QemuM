using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;
using System.Diagnostics;
using System.Text;

// A managed switch has one immutable VLAN policy per port. No policy list means transparent mode.
sealed class SwitchPortVlan {
    readonly HashSet<int> allowed;
    public readonly int AccessId;
    public bool IsTrunk { get { return AccessId == 0; } }

    SwitchPortVlan(int accessId, HashSet<int> allowed) {
        AccessId = accessId;
        this.allowed = allowed;
    }

    static bool ValidId(int id) { return id >= 1 && id <= 4094; }

    public static SwitchPortVlan Access(int id) {
        if (!ValidId(id)) throw new ArgumentOutOfRangeException("id");
        return new SwitchPortVlan(id, null);
    }

    public static SwitchPortVlan Trunk(IEnumerable<int> ids) {
        if (ids == null) throw new ArgumentNullException("ids");
        var values = new HashSet<int>();
        foreach (int id in ids)
            if (!ValidId(id) || !values.Add(id)) throw new ArgumentException("vlan-trunk-invalid", "ids");
        if (values.Count == 0) throw new ArgumentException("vlan-trunk-empty", "ids");
        return new SwitchPortVlan(0, values);
    }

    public bool Carries(int id) { return IsTrunk ? allowed.Contains(id) : AccessId == id; }
    public IEnumerable<int> SegmentIds {
        get {
            if (IsTrunk) foreach (int id in allowed) yield return id;
            else yield return AccessId;
        }
    }
}

// Wire-compatible Ethernet switch core. No guest configuration or OS network changes.
// Production entrypoint is SwitchService; the stdio entrypoint below is test-only.
sealed class LocalSwitch : IDisposable {
    internal delegate byte[] SegmentService(int vlan,byte[] frame,int etherType,long tick,out bool conflict);
    const int MaxFrame=65535,MaxMacs=4096,QueueFrames=64;
    readonly object gate=new object();
    readonly Dictionary<Tuple<int,string>,Learned> macs=new Dictionary<Tuple<int,string>,Learned>();
    readonly List<Port> ports=new List<Port>();
    readonly Queue<object> events=new Queue<object>();
    string lastEvent="";long lastOverflow=-1000;
    volatile bool closed;
    readonly bool guarded;
    readonly Func<long> clock;
    readonly HashSet<int> segments;
    readonly SegmentService segmentService;
    readonly int[] dhcpVlans;
    sealed class Learned { public Port Port;public long Seen; }
    sealed class Delivery {
        internal readonly Port Source;
        internal readonly long SourceEpoch, TargetEpoch;
        internal readonly byte[] Frame;
        internal Delivery(Port source, Port target, byte[] frame) {
            Source=source;SourceEpoch=source.VlanEpoch;TargetEpoch=target.VlanEpoch;Frame=frame;
        }
    }
    sealed class Port {
        public long Frames;
        public TcpListener Listener;public TcpClient Client;public Thread AcceptThread;
        public BlockingCollection<Delivery> Queue;public long Generation;
        public long VlanEpoch;
        public int WritesInFlight;
        public Guid Claim;public int OwnerPid;public long OwnerCreated;public int Index;
        public long LastDhcpWarning=-30000;
        public SwitchPortVlan Vlan;
    }
    public int[] Addresses { get { return ports.Select(p=>((IPEndPoint)p.Listener.LocalEndpoint).Port).ToArray(); } }
    public long Received,Sent,Dropped,Rejected;
    public LocalSwitch(int count,bool guarded=false,Func<long> clock=null,int[] requested=null,SwitchPortVlan[] vlans=null,int[] configuredSegments=null,
        SegmentService segmentService=null,int[] dhcpVlans=null){
        this.guarded=guarded;this.clock=clock??(()=>Environment.TickCount&0xffffffffL);
        this.segmentService=segmentService;this.dhcpVlans=dhcpVlans??new int[0];
        if(count<2||count>64)throw new ArgumentOutOfRangeException("count");
        if(requested!=null&&(requested.Length!=count||requested.Any(p=>p<1024||p>65535)||requested.Distinct().Count()!=count))throw new ArgumentException("ports-invalid");
        if(vlans!=null&&(vlans.Length!=count||vlans.Any(v=>v==null)))throw new ArgumentException("vlan-port-count-invalid", "vlans");
        if(configuredSegments!=null&&(vlans==null||configuredSegments.Length>64||configuredSegments.Any(id=>id<1||id>4094)||
            configuredSegments.Distinct().Count()!=configuredSegments.Length))throw new ArgumentException("vlan-segments-invalid", "configuredSegments");
        segments=new HashSet<int>(configuredSegments??(vlans==null?new int[0]:vlans.SelectMany(v=>v.SegmentIds).ToArray()));
        if(vlans!=null&&vlans.SelectMany(v=>v.SegmentIds).Any(id=>!segments.Contains(id)))
            throw new ArgumentException("vlan-segment-missing", "vlans");
        try{
            for(int i=0;i<count;i++){
                var p=new Port{Index=i,Vlan=vlans==null?null:vlans[i],Listener=new TcpListener(IPAddress.Loopback,requested==null?0:requested[i])};
                p.Listener.Server.ExclusiveAddressUse=true;p.Listener.Start(1);ports.Add(p);
            }
            Note("helper-ready",-1);
            foreach(var p in ports){p.AcceptThread=new Thread(()=>Accept(p)){IsBackground=true};p.AcceptThread.Start();}
        }catch{Dispose();throw;}
    }
    void Note(string category,int index){lock(gate){lastEvent=DateTime.UtcNow.ToString("o");if(events.Count>=32)events.Dequeue();events.Enqueue(new{time=lastEvent,category=category,port_index=index});}}
    void Accept(Port port){
        while(!closed){
            TcpClient client;
            try{client=port.Listener.AcceptTcpClient();}catch(SocketException){if(closed)return;continue;}catch(ObjectDisposedException){return;}
            client.NoDelay=true;client.SendTimeout=3000;
            int acceptedPid=0;long acceptedCreated=0;
            if(guarded){
                bool allowed=false;
                var deadline=Stopwatch.StartNew();
                try{
                    while(!closed&&deadline.ElapsedMilliseconds<8000){
                        int pid;long created;lock(gate){pid=port.OwnerPid;created=port.OwnerCreated;}
                        if(pid>0){allowed=WindowsPeer.Match(client,pid,created);acceptedPid=pid;acceptedCreated=created;break;}
                        Thread.Sleep(20);
                    }
                }
                catch(SocketException){}catch(ObjectDisposedException){}catch(System.ComponentModel.Win32Exception){}
                if(!allowed){Interlocked.Increment(ref Rejected);Note("owner-rejected",port.Index);client.Close();Thread.Sleep(20);continue;}
            }
            BlockingCollection<Delivery> queue;long generation;Guid claim;
            lock(gate){
                if(closed||port.Client!=null||(guarded&&(port.OwnerPid!=acceptedPid||port.OwnerCreated!=acceptedCreated))){Interlocked.Increment(ref Rejected);Note("port-busy",port.Index);client.Close();continue;}
                claim=port.Claim;port.Client=client;queue=new BlockingCollection<Delivery>(QueueFrames);port.Queue=queue;generation=++port.Generation;Interlocked.Exchange(ref port.Frames,0);
                Note("port-connected",port.Index);
            }
            // Only a reserved relay port sends the admission proof, before any Ethernet data.
            if(claim!=Guid.Empty){
                try{
                    byte[] proof=new byte[20];
                    claim.ToByteArray().CopyTo(proof,4);
                    client.GetStream().Write(proof,0,proof.Length);
                }catch(IOException){Disconnect(port,client,generation);continue;}
                 catch(InvalidOperationException){Disconnect(port,client,generation);continue;}
            }
            new Thread(()=>Write(port,client,queue,generation)){IsBackground=true}.Start();
            new Thread(()=>Read(port,client,generation)){IsBackground=true}.Start();
        }
    }
    static byte[] Exact(Stream stream,int count){
        byte[] data=new byte[count];int offset=0;
        var elapsed=Stopwatch.StartNew();
        while(offset<count){if(elapsed.ElapsedMilliseconds>=5000)throw new IOException("frame-timeout");if(stream.CanTimeout)stream.ReadTimeout=Math.Max(1,5000-(int)elapsed.ElapsedMilliseconds);int n=stream.Read(data,offset,count-offset);if(n==0)throw new EndOfStreamException();offset+=n;}
        return data;
    }
    static string Mac(byte[] data,int offset){return BitConverter.ToString(data,offset,6);}
    void Read(Port port,TcpClient client,long generation){
        try{
            var stream=client.GetStream();
            long window=clock();int frames=0;long bytes=0;
            while(!closed){
                // Idle links are allowed; a started header/body has a finite deadline.
                stream.ReadTimeout=Timeout.Infinite;int first=stream.ReadByte();if(first<0)break;
                long vlanEpoch=Interlocked.Read(ref port.VlanEpoch);
                stream.ReadTimeout=5000;byte[] rest=Exact(stream,3);
                uint n=((uint)first<<24)|((uint)rest[0]<<16)|((uint)rest[1]<<8)|rest[2];
                if(n<14||n>MaxFrame){Interlocked.Increment(ref Dropped);Note("malformed-frame",port.Index);break;}
                long tick=clock();if(((tick-window)&0xffffffffL)>=1000){window=tick;frames=0;bytes=0;}
                if(++frames>10000||(bytes+=n)>33554432){Interlocked.Increment(ref Dropped);Note("rate-limit",port.Index);break;}
                byte[] frame=Exact(stream,(int)n);Interlocked.Increment(ref Received);Interlocked.Increment(ref port.Frames);
                lock(gate){
                    if(port.Client!=client||port.Generation!=generation)return;
                    if(guarded&&!WindowsPeer.Alive(port.OwnerPid,port.OwnerCreated))return;
                    if(vlanEpoch!=port.VlanEpoch){Interlocked.Increment(ref Dropped);continue;}
                    Forward(port,frame,clock());
                }
            }
        }catch(EndOfStreamException){Note("partial-frame",port.Index);}catch(IOException){Note("read-error-or-timeout",port.Index);}catch(SocketException){Note("connection-error",port.Index);}catch(ObjectDisposedException){}
        finally{Disconnect(port,client,generation);}
    }
    const int Dot1Q = 0x8100;
    static int EtherType(byte[] frame, int offset) { return frame[offset] << 8 | frame[offset + 1]; }
    static bool IsVlanTag(int etherType) {
        return etherType == Dot1Q || etherType == 0x88a8 ||
               etherType == 0x9100 || etherType == 0x9200 || etherType == 0x9300;
    }

    static bool TryIngress(SwitchPortVlan policy, byte[] frame, out int vlan) {
        vlan = 0;
        if (policy == null) return true;
        int etherType = EtherType(frame, 12);
        if (!policy.IsTrunk) {
            vlan = policy.AccessId;
            return !IsVlanTag(etherType);
        }
        if (etherType != Dot1Q || frame.Length < 18 || IsVlanTag(EtherType(frame, 16))) return false;
        vlan = EtherType(frame, 14) & 0x0fff;
        return policy.Carries(vlan);
    }

    static byte[] Retag(byte[] frame, bool tagged, int vlan) {
        var result = new byte[frame.Length + (tagged ? -4 : 4)];
        Buffer.BlockCopy(frame, 0, result, 0, 12);
        if (tagged) {
            Buffer.BlockCopy(frame, 16, result, 12, frame.Length - 16);
        } else {
            result[12] = (byte)(Dot1Q >> 8);
            result[13] = (byte)(Dot1Q & 0xff);
            result[14] = (byte)(vlan >> 8);
            result[15] = (byte)(vlan & 0xff);
            Buffer.BlockCopy(frame, 12, result, 16, frame.Length - 12);
        }
        return result;
    }

    // Called with gate held. Queues hold immutable frame buffers shared by identical egresses.
    void Forward(Port port, byte[] frame, long now) {
        int vlan;
        if (!TryIngress(port.Vlan, frame, out vlan)) {
            Interlocked.Increment(ref Dropped);
            Note("vlan-ingress-rejected", port.Index);
            return;
        }
        bool ingressTagged = port.Vlan != null && port.Vlan.IsTrunk;
        if(segmentService!=null){
            try{
                bool conflict;
                var reply=segmentService(vlan,frame,ingressTagged?16:12,now,out conflict);
                if(conflict&&((now-port.LastDhcpWarning)&0xffffffffL)>=30000){
                    port.LastDhcpWarning=now;Note("dhcp-server-conflict",port.Index);
                }
                if(reply!=null){
                    if(ingressTagged)reply=Retag(reply,false,vlan);
                    if(!port.Queue.TryAdd(new Delivery(port,port,reply)))Interlocked.Increment(ref Dropped);
                }
            }catch(IOException){Note("dhcp-lease-io-error",port.Index);}
             catch(UnauthorizedAccessException){Note("dhcp-lease-io-error",port.Index);}
        }
        foreach(var key in macs.Where(pair=>((now-pair.Value.Seen)&0xffffffffL)>300000).Select(pair=>pair.Key).ToArray())macs.Remove(key);
        if((frame[6]&1)==0&&frame.Skip(6).Take(6).Any(b=>b!=0)){
            var source=Tuple.Create(vlan,Mac(frame,6));
            if(macs.Count>=MaxMacs&&!macs.ContainsKey(source))macs.Remove(macs.OrderBy(pair=>pair.Value.Seen).First().Key);
            macs[source]=new Learned{Port=port,Seen=now};
        }
        Learned destination;
        IEnumerable<Port> targets=(frame[0]&1)==0&&macs.TryGetValue(Tuple.Create(vlan,Mac(frame,0)),out destination)
            ? (IEnumerable<Port>)new[]{destination.Port} : ports;
        byte[] rewritten = null;
        foreach(var target in targets){
            if(target==port||target.Client==null||target.Vlan!=null&&!target.Vlan.Carries(vlan))continue;
            bool egressTagged = target.Vlan != null && target.Vlan.IsTrunk;
            byte[] output = frame;
            if (ingressTagged != egressTagged) {
                if (egressTagged && frame.Length > MaxFrame - 4) {
                    Interlocked.Increment(ref Dropped);
                    Note("vlan-egress-oversize", target.Index);
                    continue;
                }
                output = rewritten ?? (rewritten = Retag(frame, ingressTagged, vlan));
            }
            if(!target.Queue.TryAdd(new Delivery(port,target,output))){Interlocked.Increment(ref Dropped);if(((now-lastOverflow)&0xffffffffL)>=1000){lastOverflow=now;Note("queue-overflow",target.Index);}}
        }
    }

    // The controller supplies the owner and its expected VLAN from current status.
    // Retry a busy move after the in-flight socket writes have drained.
    internal string MoveAccess(int index,long expectedEpoch,int expected,int target,int ownerPid=0,long ownerCreated=0){
        lock(gate){
            if(closed||index<0||index>=ports.Count)throw new ArgumentOutOfRangeException("index");
            var port=ports[index];
            if(port.Client==null||port.Vlan==null||port.Vlan.IsTrunk)throw new InvalidOperationException("vlan-access-port-unavailable");
            if(guarded&&(port.OwnerPid!=ownerPid||port.OwnerCreated!=ownerCreated||!WindowsPeer.Alive(ownerPid,ownerCreated)))
                throw new InvalidOperationException("owner-invalid");
            if(!segments.Contains(target))throw new ArgumentException("vlan-segment-missing", "target");
            if(port.Vlan.AccessId==target&&(port.VlanEpoch==expectedEpoch||port.VlanEpoch-1==expectedEpoch))return "already-applied";
            if(port.VlanEpoch!=expectedEpoch||port.Vlan.AccessId!=expected)throw new InvalidOperationException("vlan-stale");
            if(port.WritesInFlight!=0)return "busy";
            Interlocked.Increment(ref port.VlanEpoch);
            port.Vlan=SwitchPortVlan.Access(target);
            foreach(var key in macs.Where(pair=>pair.Value.Port==port).Select(pair=>pair.Key).ToArray())macs.Remove(key);
            Note("vlan-access-moved",index);
            return "applied";
        }
    }

    static void ClearClaim(Port p){
        p.Claim=Guid.Empty;p.OwnerPid=0;p.OwnerCreated=0;
    }
    internal void Reserve(int index,int pid,long created,Guid operation){
        if(index<0||index>=ports.Count||operation==Guid.Empty||!WindowsPeer.Alive(pid,created))
            throw new ArgumentException("owner-invalid");
        lock(gate){
            var p=ports[index];
            if(closed)throw new ObjectDisposedException("LocalSwitch");
            if(p.Claim==operation&&p.OwnerPid==pid&&p.OwnerCreated==created)return;
            if(p.Client!=null||p.WritesInFlight!=0||(p.OwnerPid>0&&WindowsPeer.MayBeAlive(p.OwnerPid,p.OwnerCreated)))
                throw new InvalidOperationException("port-busy");
            p.OwnerPid=pid;p.OwnerCreated=created;p.Claim=operation;
        }
    }
    internal void Release(int index,int pid,long created,Guid operation){
        if(index<0||index>=ports.Count||operation==Guid.Empty)throw new ArgumentException("claim-invalid");
        lock(gate){
            var p=ports[index];
            if(p.Claim!=operation||p.OwnerPid!=pid||p.OwnerCreated!=created)return;
            if(p.Client!=null)throw new InvalidOperationException("port-connected");
            ClearClaim(p);
        }
    }
    public void Authorize(int index,int pid,long created){
        if(index<0||index>=ports.Count||!WindowsPeer.Alive(pid,created))throw new ArgumentException("owner-invalid");
        lock(gate){var p=ports[index];
            if(p.Claim!=Guid.Empty)throw new InvalidOperationException("port-reserved");
            if(p.Client!=null){if(p.OwnerPid==pid&&p.OwnerCreated==created)return;throw new InvalidOperationException("port-connected");}p.OwnerPid=pid;p.OwnerCreated=created;}
    }
    public bool CanStop(){lock(gate)return !ports.Any(p=>p.OwnerPid>0&&WindowsPeer.MayBeAlive(p.OwnerPid,p.OwnerCreated));}
    public bool HasOwners(){lock(gate)return ports.Any(p=>p.OwnerPid>0);}
    public object Status(object[] dhcpLeases=null){lock(gate)return new{protocol=1,received=Interlocked.Read(ref Received),sent=Interlocked.Read(ref Sent),dropped=Interlocked.Read(ref Dropped),rejected=Interlocked.Read(ref Rejected),learned=macs.Count,last_event_utc=lastEvent,events=events.ToArray(),dhcp_vlans=dhcpVlans,dhcp_leases=dhcpLeases??new object[0],ports=ports.Select((p,i)=>new{index=i,frames=Interlocked.Read(ref p.Frames),port=((IPEndPoint)p.Listener.LocalEndpoint).Port,connected=p.Client!=null,authorized=p.OwnerPid>0,claim=p.Claim==Guid.Empty?null:p.Claim.ToString("N"),access_vlan=p.Vlan==null||p.Vlan.IsTrunk?(int?)null:p.Vlan.AccessId,vlan_epoch=p.VlanEpoch}).ToArray()};}
    void Write(Port port,TcpClient client,BlockingCollection<Delivery> queue,long generation){
        try{
            var stream=client.GetStream();
            foreach(var delivery in queue.GetConsumingEnumerable()){
                lock(gate){
                    if(port.Client!=client||port.Generation!=generation)return;
                    if(delivery.SourceEpoch!=delivery.Source.VlanEpoch||delivery.TargetEpoch!=port.VlanEpoch){
                        Interlocked.Increment(ref Dropped);
                        continue;
                    }
                    delivery.Source.WritesInFlight++;
                    port.WritesInFlight++;
                }
                try{
                    byte[] frame=delivery.Frame;
                    int n=frame.Length;byte[] header={(byte)(n>>24),(byte)(n>>16),(byte)(n>>8),(byte)n};
                    stream.Write(header,0,4);stream.Write(frame,0,n);Interlocked.Increment(ref Sent);Interlocked.Increment(ref port.Frames);
                }finally{
                    lock(gate){delivery.Source.WritesInFlight--;port.WritesInFlight--;}
                }
            }
        }catch(IOException){}catch(SocketException){}catch(ObjectDisposedException){}
        finally{Disconnect(port,client,generation);}
    }
    void Disconnect(Port port,TcpClient client,long generation){
        lock(gate){
            if(port.Client!=client||port.Generation!=generation)return;
            port.Client=null;port.Queue.CompleteAdding();if(port.Claim!=Guid.Empty)ClearClaim(port);
            Note("port-disconnected",port.Index);
            foreach(var key in macs.Where(pair=>pair.Value.Port==port).Select(pair=>pair.Key).ToArray())macs.Remove(key);
        }
        client.Close();
    }
    public void Dispose(){
        lock(gate){
            if(closed)return;closed=true;
            foreach(var p in ports){p.Listener.Stop();if(p.Client!=null){p.Queue.CompleteAdding();p.Client.Close();p.Client=null;}}
            macs.Clear();
        }
    }
    static string CommandLine(){
        var text=new StringBuilder();
        while(true){int c=Console.In.Read();if(c<0)return text.Length==0?null:text.ToString();if(c==10)return text.ToString();if(text.Length>=4096)throw new ArgumentException("command-too-long");if(c!=13)text.Append((char)c);}
    }
    static int Main(string[] args){
        try{
            int count;if(args.Length!=2||(args[0]!="--test-ports"&&args[0]!="--guarded-ports")||!Int32.TryParse(args[1],out count))return 2;
            bool guarded=args[0]=="--guarded-ports";
            using(var network=new LocalSwitch(count,guarded)){
                if(!guarded){Console.WriteLine(String.Join(",",network.Addresses));Console.Out.Flush();Console.ReadLine();return 0;}
                var json=new JavaScriptSerializer{MaxJsonLength=4096};Console.WriteLine(json.Serialize(network.Status()));Console.Out.Flush();
                while(true){
                    string line=CommandLine();if(line==null)return 0;
                    try{
                        var command=json.Deserialize<Dictionary<string,object>>(line);
                        if(Convert.ToInt32(command["protocol"])!=1)throw new ArgumentException("protocol-mismatch");
                        string action=(string)command["action"];
                        if(action=="quit")return 0;
                        if(action=="authorize")network.Authorize(Convert.ToInt32(command["index"]),Convert.ToInt32(command["pid"]),Convert.ToInt64(command["created"]));
                        else if(action!="status")throw new ArgumentException("action-invalid");
                        Console.WriteLine(json.Serialize(network.Status()));
                    }catch(Exception error){Console.WriteLine(json.Serialize(new{protocol=1,error=error.Message}));}
                    Console.Out.Flush();
                }
            }
        }catch(Exception error){Console.Error.WriteLine(error.Message);return 1;}
    }
}
