using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
static class SwitchCoreTests {
    static byte[] Frame(int source,int target){byte[] f=new byte[60];f[0]=0x52;f[5]=(byte)target;f[6]=0x52;f[10]=(byte)(source>>8);f[11]=(byte)source;f[12]=8;return f;}
    static void Send(TcpClient c,byte[] f){byte[] h={0,0,0,(byte)f.Length};c.GetStream().Write(h,0,4);c.GetStream().Write(f,0,f.Length);}
    static void Receive(TcpClient c){byte[] f=new byte[64];int n=0;while(n<f.Length){int read=c.GetStream().Read(f,n,f.Length-n);if(read==0)throw new Exception("EOF");n+=read;}}
    static void Quiet(TcpClient c){try{c.GetStream().ReadByte();throw new Exception("unexpected frame");}catch(IOException){}}
    static void Expect(TcpClient client,byte[] frame){
        var expected=new byte[frame.Length+4];
        expected[2]=(byte)(frame.Length>>8);
        expected[3]=(byte)frame.Length;
        Buffer.BlockCopy(frame,0,expected,4,frame.Length);
        var stream=client.GetStream();
        for(int i=0;i<expected.Length;i++)
            if(stream.ReadByte()!=expected[i])throw new Exception("unexpected frame byte "+i);
    }
    static byte[] Tag(byte[] frame,int tci){
        var result=new byte[frame.Length+4];
        Buffer.BlockCopy(frame,0,result,0,12);
        result[12]=0x81;result[14]=(byte)(tci>>8);result[15]=(byte)tci;
        Buffer.BlockCopy(frame,12,result,16,frame.Length-12);
        return result;
    }
    static void ManagedVlans(){
        var policies=new[]{SwitchPortVlan.Access(10),SwitchPortVlan.Access(10),SwitchPortVlan.Access(20),
            SwitchPortVlan.Trunk(new[]{10,20}),SwitchPortVlan.Trunk(new[]{10})};
        using(var network=new LocalSwitch(policies.Length,vlans:policies))
        using(var a=new TcpClient())using(var b=new TcpClient())using(var c=new TcpClient())
        using(var trunk=new TcpClient())using(var restricted=new TcpClient()){
            int[] ports=network.Addresses;
            var clients=new[]{a,b,c,trunk,restricted};
            for(int i=0;i<clients.Length;i++){
                clients[i].Connect(IPAddress.Loopback,ports[i]);clients[i].ReceiveTimeout=300;
            }
            var json=new JavaScriptSerializer();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while(json.Serialize(network.Status()).Split(new[]{"\"connected\":true"},StringSplitOptions.None).Length!=6){
                if(watch.ElapsedMilliseconds>=3000)throw new Exception("VLAN ports did not connect");
                Thread.Sleep(10);
            }

            var broadcast=Frame(1,9);
            for(int i=0;i<6;i++)broadcast[i]=255;
            Send(a,broadcast);
            Expect(b,broadcast);Expect(trunk,Tag(broadcast,10));Expect(restricted,Tag(broadcast,10));Quiet(c);

            var sameSource=Frame(1,9);
            Send(c,sameSource);
            Expect(trunk,Tag(sameSource,20));Quiet(a);Quiet(b);Quiet(restricted);

            var known=Frame(2,1);
            Send(b,known);
            Expect(a,known);Quiet(c);Quiet(trunk);Quiet(restricted);

            var priorityTagged=Tag(Frame(3,8),0xa00a);
            Send(trunk,priorityTagged);
            Expect(a,Frame(3,8));Expect(b,Frame(3,8));Expect(restricted,priorityTagged);Quiet(c);

            var doubleTagged=Tag(Tag(Frame(4,8),10),10);
            Send(trunk,doubleTagged);
            Send(trunk,Tag(Frame(4,8),0));
            Send(trunk,Tag(Frame(4,8),4095));
            Send(trunk,Frame(4,8));
            var providerTag=Tag(Frame(4,8),10);
            providerTag[12]=0x88;providerTag[13]=0xa8;
            Send(trunk,providerTag);
            var shortTag=new byte[15];shortTag[12]=0x81;
            Send(trunk,shortTag);
            Send(trunk,Tag(Frame(4,8),10));
            Expect(a,Frame(4,8));Expect(b,Frame(4,8));Expect(restricted,Tag(Frame(4,8),10));Quiet(c);

            Send(restricted,Tag(Frame(5,8),20));
            Send(restricted,Tag(Frame(5,8),10));
            Expect(a,Frame(5,8));Expect(b,Frame(5,8));Expect(trunk,Tag(Frame(5,8),10));Quiet(c);

            Send(a,Tag(Frame(6,8),10));
            Send(a,Frame(6,8));
            Expect(b,Frame(6,8));Expect(trunk,Tag(Frame(6,8),10));Expect(restricted,Tag(Frame(6,8),10));Quiet(c);
            if(Interlocked.Read(ref network.Dropped)!=8)throw new Exception("invalid VLAN frames not counted");
        }

        using(var network=new LocalSwitch(2))using(var a=new TcpClient())using(var b=new TcpClient()){
            a.Connect(IPAddress.Loopback,network.Addresses[0]);
            b.Connect(IPAddress.Loopback,network.Addresses[1]);b.ReceiveTimeout=1000;
            var json=new JavaScriptSerializer();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while(json.Serialize(network.Status()).Split(new[]{"\"connected\":true"},StringSplitOptions.None).Length!=3){
                if(watch.ElapsedMilliseconds>=3000)throw new Exception("transparent ports did not connect");
                Thread.Sleep(10);
            }
            var transparent=Tag(Tag(Frame(1,2),20),10);
            Send(a,transparent);
            Expect(b,transparent);
        }
        try{SwitchPortVlan.Trunk(new[]{10,10});throw new Exception("duplicate trunk VLAN accepted");}catch(ArgumentException){}
        try{SwitchPortVlan.Trunk(new int[0]);throw new Exception("empty trunk accepted");}catch(ArgumentException){}
        try{SwitchPortVlan.Access(4095);throw new Exception("reserved VLAN accepted");}catch(ArgumentOutOfRangeException){}
        Console.WriteLine("VLAN isolation, MAC scope, byte-exact access/trunk and legacy passthrough: passed");
    }
    static void MoveAccessLive(){
        var rules=new[]{SwitchPortVlan.Access(10),SwitchPortVlan.Access(10),SwitchPortVlan.Access(20)};
        using(var network=new LocalSwitch(3,vlans:rules,configuredSegments:new[]{10,20,30}))
        using(var a=new TcpClient())using(var b=new TcpClient())using(var c=new TcpClient()){
            var clients=new[]{a,b,c};
            for(int i=0;i<clients.Length;i++){
                clients[i].Connect(IPAddress.Loopback,network.Addresses[i]);clients[i].ReceiveTimeout=300;
            }
            var json=new JavaScriptSerializer();
            var watch=System.Diagnostics.Stopwatch.StartNew();
            while(json.Serialize(network.Status()).Split(new[]{"\"connected\":true"},StringSplitOptions.None).Length!=4){
                if(watch.ElapsedMilliseconds>=3000)throw new Exception("VLAN ports did not connect");
                Thread.Sleep(10);
            }
            Send(a,Frame(1,2));Expect(b,Frame(1,2));Quiet(c);
            if(network.MoveAccess(0,0,10,20)!="applied")throw new Exception("first move failed");
            if(network.MoveAccess(0,0,10,20)!="already-applied")throw new Exception("duplicate move failed");
            Send(a,Frame(1,3));Expect(c,Frame(1,3));Quiet(b);
            Send(c,Frame(3,1));Expect(a,Frame(3,1));Quiet(b);
            Send(b,Frame(2,1));Quiet(a);Quiet(c);
            if(network.MoveAccess(0,1,20,10)!="applied")throw new Exception("return move failed");
            try{network.MoveAccess(0,0,10,20);throw new Exception("stale move applied");}catch(InvalidOperationException){}
            Send(a,Frame(1,2));Expect(b,Frame(1,2));Quiet(c);
            if(network.MoveAccess(0,2,10,30)!="applied")throw new Exception("unused declared segment not reachable");
            Send(a,Frame(1,2));Quiet(b);Quiet(c);
        }
        Console.WriteLine("Live access move preserves sockets, enforces VLAN isolation and rejects stale retries: passed");
    }

    static int Main(){
        try{
            MoveAccessLive();
            ManagedVlans();
            long now=0;
            using(var s=new LocalSwitch(3,false,()=>Interlocked.Read(ref now)))using(var a=new TcpClient())using(var b=new TcpClient())using(var c=new TcpClient()){
                int[] ports=s.Addresses;a.Connect(IPAddress.Loopback,ports[0]);b.Connect(IPAddress.Loopback,ports[1]);c.Connect(IPAddress.Loopback,ports[2]);
                a.ReceiveTimeout=b.ReceiveTimeout=c.ReceiveTimeout=300;Thread.Sleep(100);
                Send(a,Frame(1,2));Receive(b);Receive(c);
                Send(b,Frame(2,1));Receive(a);Quiet(c);
                Interlocked.Exchange(ref now,300001);Send(b,Frame(2,1));Receive(a);Receive(c);
                Send(c,Frame(1,2));Receive(b);Quiet(a);
                Send(b,Frame(2,1));Receive(c);Quiet(a);
                for(int i=3;i<4200;i++){Send(a,Frame(i,2));Receive(b);}
                string status=new JavaScriptSerializer().Serialize(s.Status());if(!status.Contains("\"learned\":4096"))throw new Exception(status);
                c.Close();Thread.Sleep(100);Send(b,Frame(2,1));Receive(a);
                Interlocked.Exchange(ref now,301001);
                try{for(int i=0;i<10002;i++)Send(a,Frame(7,2));}catch(IOException){}
                a.ReceiveTimeout=5000;
                try{if(a.GetStream().ReadByte()!=-1)throw new Exception("rate limit did not disconnect sender");}catch(IOException error){var socket=error.InnerException as SocketException;if(socket==null||(socket.SocketErrorCode!=SocketError.ConnectionReset&&socket.SocketErrorCode!=SocketError.ConnectionAborted))throw;}
            }
            using(var network=new LocalSwitch(2)){
                for(int i=0;i<40;i++)using(var client=new TcpClient()){
                    client.Connect(IPAddress.Loopback,network.Addresses[0]);client.ReceiveTimeout=3000;client.GetStream().Write(new byte[4],0,4);if(client.GetStream().ReadByte()!=-1)throw new Exception("malformed sender not closed");
                }
                var snapshot=(System.Collections.Generic.Dictionary<string,object>)new JavaScriptSerializer().DeserializeObject(new JavaScriptSerializer().Serialize(network.Status()));
                if(((object[])snapshot["events"]).Length!=32||String.IsNullOrEmpty((string)snapshot["last_event_utc"]))throw new Exception("event ring not bounded or timestamp missing");
                string json=new JavaScriptSerializer().Serialize(snapshot);if(!json.Contains("malformed-frame")||json.Contains("payload"))throw new Exception("unsafe or missing diagnostic event");
            }
            Console.WriteLine("MAC aging, move, capacity, disconnect, rate limit and bounded private event ring: passed");return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
