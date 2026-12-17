using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

// A private server for the per-adapter relay. Frame traffic stays on the loopback TCP ports.
sealed class HotRelayService {
    readonly HotNetworkRelay relay;
    readonly string run;
    readonly Stopwatch startup=Stopwatch.StartNew();
    int guestPid;
    long guestCreated;
    bool stopping;
    bool temporaryNic;
    HotRelayNat prepared,active;
    void DiscardPrepared(){
        if(prepared!=null){prepared.Dispose();prepared=null;}
    }

    internal HotRelayService(HotNetworkRelay relay,string run){this.relay=relay;this.run=run;}

    internal static int Run(string[] args){
        Guid id;int port;
        if(args.Length!=4||!Guid.TryParseExact(args[1],"N",out id)||id==Guid.Empty||
            !Int32.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out port)||port<1024||port>65535)
            return 2;
        string marker=Path.GetFullPath(args[3]);
        if(Path.GetFileName(marker)!=args[1]+".relay.lock")return 2;
        SwitchDhcpPath.Check(marker);
        var receipt=new HotRelayReceipt(Path.ChangeExtension(marker,"json"));
        using(var lease=new FileStream(marker,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read)){
            try{
                using(var relay=new HotNetworkRelay(receipt.Save,port)){
                    var service=new HotRelayService(relay,args[1]){temporaryNic=args[0]=="--nic-relay"};
                    try{service.Serve();}
                    finally{service.DiscardPrepared();if(service.active!=null)service.active.Dispose();}
                }
            }finally{
                lease.Dispose();
                try{File.Delete(marker);}catch(IOException){}
            }
        }
        return 0;
    }

    void Serve(){
        var json=new JavaScriptSerializer {MaxJsonLength=8192,RecursionLimit=12};
        var security=SwitchService.LocalPipeSecurity();
        while(!stopping&&!ShouldExit()){
            using(var pipe=new NamedPipeServerStream("qemum-relay-"+run,PipeDirection.InOut,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,8192,security)){
                var pending=pipe.BeginWaitForConnection(null,null);
                using(var ready=pending.AsyncWaitHandle){
                    while(!ready.WaitOne(500)){
                        if(ShouldExit()){
                            pipe.Dispose();
                            try{pipe.EndWaitForConnection(pending);}
                            catch(IOException){}catch(ObjectDisposedException){}
                            return;
                        }
                    }
                    pipe.EndWaitForConnection(pending);
                }
                using(var deadline=new Timer(_=>{try{pipe.Dispose();}catch(ObjectDisposedException){}},null,8000,Timeout.Infinite)){
                    try{
                        object response;
                        try{
                            var request=json.Deserialize<Dictionary<string,object>>(SwitchService.ReadCommand(pipe));
                            response=Reply(Dispatch(request));
                        }catch(Exception error){response=new{protocol=1,run_id=run,error=error.Message,category="relay-control"};}
                        var bytes=Encoding.UTF8.GetBytes(json.Serialize(response)+"\n");
                        pipe.Write(bytes,0,bytes.Length);
                        pipe.Flush();
                    }catch(IOException){}catch(ObjectDisposedException){}
                }
            }
        }
    }

    internal object Dispatch(Dictionary<string,object> command){
        if(command==null||Number(command,"protocol")!=1||(string)command["run_id"]!=run)
            throw new IOException("relay-identity-mismatch");
        string result=null;
        switch((string)command["action"]){
            case "status":
                break;
            case "authorize":
                int pid=checked((int)Number(command,"pid"));
                long created=Number(command,"created");
                if(!WindowsPeer.Alive(pid,created))throw new IOException("relay-guest-owner-invalid");
                relay.AuthorizeGuest(pid,created);
                guestPid=pid;guestCreated=created;
                break;
            case "cable":
                relay.Cable(Number(command,"epoch"),Number(command,"cable_epoch"),(bool)command["up"]);
                break;
            case "prepare-nat":
                Guid token=Guid.ParseExact((string)command["operation"],"N");
                if(token==Guid.Empty||guestPid==0||GuestEnded())throw new IOException("nat-owner-invalid");
                if(prepared!=null&&prepared.Operation!=token)throw new IOException("nat-busy");
                if(prepared==null)prepared=new HotRelayNat(guestPid,guestCreated,token,
                    command.ContainsKey("external")&&(bool)command["external"],
                    command.ContainsKey("rules")?(string)command["rules"]:"");
                return new{port=relay.Port,route=relay.Status(),target=prepared.Target.Describe()};
            case "relay-move":
                var target=(Dictionary<string,object>)command["target"];
                var destination=new HotRelayTarget(Guid.ParseExact((string)target["network"],"N"),(string)target["kind"],
                    checked((int)Number(target,"port")),checked((int)Number(target,"pid")),Number(target,"created"));
                Guid operation=Guid.ParseExact((string)command["operation"],"N");
                bool useNat=prepared!=null&&prepared.Operation==operation&&prepared.Target.Same(destination);
                if(destination.Kind=="nat"&&!useNat&&(active==null||!active.Target.Same(destination)))
                    throw new IOException("nat-not-prepared");
                try{
                    result=relay.Move(operation,Number(command,"epoch"),destination);
                    if(result=="applied"){
                        var old=active;active=useNat?prepared:null;
                        if(useNat)prepared=null;
                        if(old!=null)old.Dispose();
                    }
                }finally{if(useNat)DiscardPrepared();}
                break;
            case "quit":
                if(!temporaryNic&&guestPid!=0&&!GuestEnded())throw new IOException("relay-guest-still-alive");
                stopping=true;
                break;
            default:
                throw new IOException("relay-action-invalid");
        }
        return new{port=relay.Port,route=relay.Status(),result=result};
    }

    static long Number(Dictionary<string,object> row,string key){
        object value=row[key];
        if(value is int)return (int)value;
        if(value is long)return (long)value;
        throw new IOException("relay-number-invalid");
    }

    object Reply(object value){
        using(var process=Process.GetCurrentProcess())return new{protocol=1,run_id=run,pid=process.Id,
            created=process.StartTime.ToUniversalTime().ToFileTimeUtc(),network=value};
    }

    bool GuestEnded(){return guestPid!=0&&!WindowsPeer.MayBeAlive(guestPid,guestCreated);}
    bool ShouldExit(){
        if(prepared!=null&&(prepared.Exited||prepared.Age.ElapsedMilliseconds>15000))DiscardPrepared();
        return guestPid==0?startup.ElapsedMilliseconds>=20000:GuestEnded();}
}
