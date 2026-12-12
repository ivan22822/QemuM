using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;

static class HotRelayTests {
    static readonly JavaScriptSerializer Json=new JavaScriptSerializer();
    static void Check(bool success,string operation){if(!success)throw new Exception(operation);}
    static Dictionary<string,object> Status(HotNetworkRelay relay){
        return Json.Deserialize<Dictionary<string,object>>(Json.Serialize(relay.Status()));
    }
    static void WaitFor(Func<bool> ready,string label){
        var timer=Stopwatch.StartNew();
        while(!ready()){
            Check(timer.ElapsedMilliseconds<4000,label);
            Thread.Sleep(20);
        }
    }
    static TcpClient Accept(TcpListener endpoint){
        WaitFor(endpoint.Pending,"expected TCP connection");
        var client=endpoint.AcceptTcpClient();
        client.ReceiveTimeout=3000;
        client.SendTimeout=3000;
        return client;
    }
    static byte[] Frame(byte marker){
        var frame=new byte[18];frame[3]=14;frame[4]=marker;
        return frame;
    }
    static void Transfer(TcpClient source,TcpClient destination,byte marker){
        byte[] expected=Frame(marker),actual=new byte[expected.Length];
        source.GetStream().Write(expected,0,expected.Length);
        int length=0;
        while(length<actual.Length){
            int count=destination.GetStream().Read(actual,length,actual.Length-length);
            Check(count!=0,"unexpected TCP EOF");
            length+=count;
        }
        Check(actual.SequenceEqual(expected),"wrong Ethernet frame");
    }
    static void ExpectClosed(TcpClient client){
        var stream=client.GetStream();
        try{Check(stream.ReadByte()==-1,"old upstream stayed connected");}
        catch(IOException failure){
            var socket=failure.InnerException as SocketException;
            if(socket==null||socket.SocketErrorCode!=SocketError.ConnectionReset)throw;
        }
    }
    static void Fails(Action run,string label){
        try{run();}
        catch(InvalidOperationException){return;}
        catch(IOException){return;}
        catch(SocketException){return;}
        throw new Exception(label);
    }
    static Dictionary<string,object> Request(string run,string action){
        return new Dictionary<string,object>{{"protocol",1},{"run_id",run},{"action",action}};
    }
    static object Move(HotNetworkRelay relay,HotRelayService service,string run,Guid op,int epoch,HotRelayTarget target){
        // Raw test listeners mimic the framed NAT uplink, without starting QEMU.
        if(target.Kind=="nat")return relay.Move(op,epoch,target);
        var call=Request(run,"relay-move");
        call["operation"]=op.ToString("N");call["epoch"]=epoch;
        call["target"]=Json.Deserialize<Dictionary<string,object>>(Json.Serialize(target.Describe()));
        return Json.Deserialize<Dictionary<string,object>>(Json.Serialize(service.Dispatch(call)))["result"];
    }
    static bool Occupied(LocalSwitch network){
        var state=(Dictionary<string,object>)Json.DeserializeObject(Json.Serialize(network.Status()));
        return (bool)((Dictionary<string,object>)((object[])state["ports"])[0])["connected"];
    }
    static void BusyPort(string receiptPath){
        // Isolate admission from Windows identity checks. Both endpoints are local test processes.
        var source=new TcpListener(IPAddress.Loopback,0);
        source.Start();
        try{
            using(var target=new LocalSwitch(2))
            using(var incumbent=new TcpClient("127.0.0.1",target.Addresses[0]))
            using(var relay=new HotNetworkRelay(new HotRelayReceipt(receiptPath).Save,peerMatches:(s,p,t)=>true))
            using(var guest=new TcpClient("127.0.0.1",relay.Port)){
                relay.AuthorizeGuest(1,1);
                WaitFor(()=>Occupied(target)&&(bool)Status(relay)["guest_connected"],"busy fixture not ready");
                relay.Move(Guid.NewGuid(),0,new HotRelayTarget(Guid.NewGuid(),"nat",((IPEndPoint)source.LocalEndpoint).Port,1,1));
                using(var old=Accept(source)){
                    Transfer(guest,old,9);
                    var original=File.ReadAllText(receiptPath);
                    var busy=new HotRelayTarget(Guid.NewGuid(),"switch",target.Addresses[0],1,1);
                    Fails(()=>relay.Move(Guid.NewGuid(),1,busy),"busy switch port committed");
                    Check(Occupied(target)&&File.ReadAllText(receiptPath)==original,"owner or receipt changed");
                    Check(Convert.ToInt32(Status(relay)["epoch"])==1,"busy target advanced epoch");
                    Transfer(guest,old,10);
                    Transfer(old,guest,11);
                }
                using(var process=Process.GetCurrentProcess()){
                    long created=process.StartTime.ToUniversalTime().ToFileTimeUtc();
                    int pid=process.Id;
                    var op=Guid.NewGuid();var stale=Guid.NewGuid();
                    target.Reserve(1,pid,created,stale);
                    Fails(()=>target.Reserve(1,pid,created,op),"replaced existing claim");
                    Fails(()=>target.Authorize(1,pid,created),"authorize bypassed claim");
                    target.Release(1,pid,created,stale);
                    target.Reserve(1,pid,created,op);
                    target.Release(1,pid,created,stale);
                    var next=new HotRelayTarget(Guid.NewGuid(),"switch",target.Addresses[1],pid,created);
                    Check(relay.Move(op,1,next)=="applied","reserved port not admitted");
                    Fails(()=>target.Release(1,pid,created,op),"released connected port");
                    Transfer(guest,incumbent,13);
                    relay.Dispose();
                    WaitFor(()=>!Json.Serialize(target.Status()).Contains(op.ToString("N")),"claim leaked after EOF");
                }
            }
        }finally{source.Stop();}
    }
    static int Main(string[] args){
        string folder=args[0];
        string receiptPath=Path.Combine(folder,"confirmed-route.json");
        var receipt=new HotRelayReceipt(receiptPath);
        var firstListener=new TcpListener(IPAddress.Loopback,0);
        var secondListener=new TcpListener(IPAddress.Loopback,0);
        var failedListener=new TcpListener(IPAddress.Loopback,0);
        firstListener.Start();secondListener.Start();failedListener.Start();
        try{
            if(args.Skip(1).Contains("--busy-port")){
                Check(args.Skip(1).Contains("--fixture"),"busy probe requires --fixture");
                BusyPort(receiptPath);
                Console.WriteLine("PASS busy port rollback; peer=test fixture");
                return 0;
            }
            using(var owner=Process.GetCurrentProcess()){
            long created=owner.StartTime.ToUniversalTime().ToFileTimeUtc();
            bool fixture=args.Skip(1).Contains("--fixture");
            Func<TcpClient,int,long,bool> matches=fixture?
                new Func<TcpClient,int,long,bool>((socket,pid,time)=>pid==owner.Id&&time==created):null;
            using(var relay=new HotNetworkRelay(receipt.Save,peerMatches:matches))
            using(var guest=new TcpClient("127.0.0.1",relay.Port)){
                var firstTarget=new HotRelayTarget(Guid.NewGuid(),"nat",((IPEndPoint)firstListener.LocalEndpoint).Port,owner.Id,created);
                var secondTarget=new HotRelayTarget(Guid.NewGuid(),"nat",((IPEndPoint)secondListener.LocalEndpoint).Port,owner.Id,created);
                var failedTarget=new HotRelayTarget(Guid.NewGuid(),"nat",((IPEndPoint)failedListener.LocalEndpoint).Port,owner.Id,created);
                var unknownOwner=new HotRelayTarget(failedTarget.Network,"switch",failedTarget.Port,owner.Id,created+1);
                string run=Guid.NewGuid().ToString("N");
                var service=new HotRelayService(relay,run);
                var authorize=Request(run,"authorize");authorize["pid"]=owner.Id;authorize["created"]=created;
                Fails(()=>service.Dispatch(Request(Guid.NewGuid().ToString("N"),"status")),"foreign control identity authorized");
                service.Dispatch(authorize);
                WaitFor(()=>Convert.ToBoolean(Status(relay)["guest_connected"]),"guest ownership was not verified");
                var start=Guid.NewGuid();
                Check((string)Move(relay,service,run,start,0,firstTarget)=="applied","first route");
                using(var first=Accept(firstListener)){
                    Transfer(guest,first,1);
                    Transfer(first,guest,2);
                    string original=File.ReadAllText(receiptPath);
                    // Keep the address reserved without listening so no other process can take it.
                    using(var idle=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp)){
                        idle.ExclusiveAddressUse=true;
                        idle.Bind(new IPEndPoint(IPAddress.Loopback,0));
                        var unavailable=new HotRelayTarget(Guid.NewGuid(),"switch",((IPEndPoint)idle.LocalEndPoint).Port,owner.Id,created);
                        string before=Json.Serialize(relay.Status());
                        try{
                            Move(relay,service,run,Guid.NewGuid(),1,unavailable);
                            throw new Exception("unavailable target accepted");
                        }catch(SocketException error){
                            if(error.SocketErrorCode!=SocketError.ConnectionRefused)throw;
                        }catch(IOException error){
                            if(error.Message!="relay-target-timeout")throw;
                        }
                        Check(Json.Serialize(relay.Status())==before,"failed connect changed route");
                        Check(File.ReadAllText(receiptPath)==original,"failed connect changed receipt");
                        Transfer(guest,first,7);
                        Transfer(first,guest,8);
                    }
                    Fails(()=>Move(relay,service,run,Guid.NewGuid(),0,secondTarget),"stale epoch accepted");
                    Check(!secondListener.Pending(),"stale call opened a socket");
                    Fails(()=>Move(relay,service,run,Guid.NewGuid(),1,unknownOwner),"wrong TCP peer creation time accepted");
                    using(var refused=Accept(failedListener))ExpectClosed(refused);
                    Transfer(guest,first,3);
                    using(var guard=new FileStream(receiptPath,FileMode.Open,FileAccess.Read,FileShare.Read)){
                        try{
                            Move(relay,service,run,Guid.NewGuid(),1,failedTarget);
                            throw new Exception("receipt write failure reported success");
                        }catch(IOException error){
                            Check(error.Message=="relay-receipt-write-failed","unexpected rollback cause");
                        }
                        Check(File.ReadAllText(receiptPath)==original,"receipt changed after a failed write");
                    }
                    using(var discarded=Accept(failedListener))ExpectClosed(discarded);
                    Transfer(first,guest,4);
                    Check(Convert.ToInt32(Status(relay)["epoch"])==1,"failed move advanced epoch");

                    var move=Guid.NewGuid();
                    Check((string)Move(relay,service,run,move,1,secondTarget)=="applied","second route");
                    using(var second=Accept(secondListener)){
                        ExpectClosed(first);
                        Check((string)Move(relay,service,run,move,1,secondTarget)=="already-applied","lost reply was not idempotent");
                        Check(!secondListener.Pending(),"retry made a second connection");
                        Check(Convert.ToString(Status(relay)["operation"])==move.ToString("N"),"status lost operation identity");
                        Check(File.ReadAllText(receiptPath).Contains(move.ToString("N")),"confirmed move not saved");
                        Transfer(guest,second,5);
                        Transfer(second,guest,6);
                        Fails(()=>service.Dispatch(Request(run,"quit")),"quit accepted while the guest was live");
                    }
                    WaitFor(()=>!Convert.ToBoolean(Status(relay)["connected"]),"closed target still connected");
                    Check((string)Move(relay,service,run,move,1,secondTarget)=="already-applied","lost commit after EOF");
                    Check(!secondListener.Pending()&&!Convert.ToBoolean(Status(relay)["connected"]),
                          "replay revived disconnected target");
                    Check(Convert.ToBoolean(Status(relay)["guest_connected"]),"target EOF dropped guest");
                }
            }
            Console.WriteLine("PASS unavailable target, framed switching, stale request, persistence rollback, lost reply and replay after EOF; peer="+
                (fixture?"test fixture":"Windows TCP owner table"));
            }
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally{firstListener.Stop();secondListener.Stop();failedListener.Stop();}
    }
}
