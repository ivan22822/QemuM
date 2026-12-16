using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;

sealed class HotRelayTarget {
    public readonly Guid Network;
    public readonly string Kind;
    public readonly int Port,Pid;
    public readonly long Created;

    internal HotRelayTarget(Guid network,string kind,int port,int pid,long created){
        if(network==Guid.Empty||(kind!="switch"&&kind!="nat")||port<1024||port>65535||pid<=0||created<=0)
            throw new ArgumentException("relay-target-invalid");
        Network=network;Kind=kind;Port=port;Pid=pid;Created=created;
    }

    internal bool Same(HotRelayTarget other){
        return other!=null&&Network==other.Network&&Kind==other.Kind&&Port==other.Port&&Pid==other.Pid&&Created==other.Created;
    }

    internal object Describe(){
        return new{network=Network.ToString("N"),kind=Kind,port=Port,pid=Pid,created=Created};
    }
}

// One long-lived QEMU TCP connection and exactly one active, independently
// verified upstream peer. The caller owns the lifecycle of the switch or NAT helper.
sealed class HotNetworkRelay : IDisposable {
    const int Timeout=2000, MaxFrame=65535;
    readonly object gate=new object(), routing=new object();
    readonly TcpListener listener;
    readonly Thread accepting;
    readonly Func<TcpClient,int,long,bool> peerMatches;
    readonly Action<object> save;
    readonly ManualResetEventSlim haveGuestIdentity=new ManualResetEventSlim();
    volatile bool disposed;
    int guestPid;
    long guestCreated;
    TcpClient guest,upstream;
    HotRelayTarget confirmed;
    long epoch,cableEpoch;
    bool cable=true;
    Guid lastOperation;

    internal HotNetworkRelay(Action<object> save,int port=0,Func<TcpClient,int,long,bool> peerMatches=null){
        if(save==null)throw new ArgumentNullException("save");
        this.save=save;
        this.peerMatches=peerMatches??WindowsPeer.Match;
        listener=new TcpListener(IPAddress.Loopback,port);
        try{
            listener.Server.ExclusiveAddressUse=true;
            listener.Start(1);
            Port=((IPEndPoint)listener.LocalEndpoint).Port;
            accepting=new Thread(Accept){IsBackground=true};
            accepting.Start();
        }catch{listener.Stop();haveGuestIdentity.Dispose();throw;}
    }

    internal int Port {get;private set;}

    internal void AuthorizeGuest(int pid,long created){
        if(pid<=0||created<=0)throw new ArgumentException("relay-guest-invalid");
        lock(gate){
            RequireOpen();
            if(guestPid!=0&&(guestPid!=pid||guestCreated!=created))throw new InvalidOperationException("relay-guest-changed");
            guestPid=pid;guestCreated=created;
            haveGuestIdentity.Set();
        }
    }

    internal void Cable(long expectedRoute,long expectedCable,bool up){
        lock(gate){
            RequireOpen();
            if(expectedRoute!=epoch||expectedCable!=cableEpoch)throw new IOException("relay-changed");
            cable=up;
            cableEpoch++;
        }
    }

    internal object Status(){
        lock(gate)return new{epoch=epoch,cable=cable,cable_epoch=cableEpoch,operation=lastOperation.ToString("N"),
            target=confirmed==null?null:confirmed.Describe(),connected=upstream!=null,guest_connected=guest!=null};
    }

    internal string Move(Guid operation,long expectedEpoch,HotRelayTarget destination){
        if(operation==Guid.Empty||expectedEpoch<0||destination==null||destination.Port==Port)
            throw new ArgumentException("relay-move-invalid");
        // Prepare the next peer without interrupting traffic on the current route.
        lock(routing){
            lock(gate){
                RequireOpen();
                if(operation==lastOperation){
                    if(expectedEpoch==epoch-1&&confirmed.Same(destination))return "already-applied";
                    throw new InvalidOperationException("relay-operation-reused");
                }
                if(expectedEpoch!=epoch)throw new InvalidOperationException("relay-route-stale");
                if(guest==null)throw new InvalidOperationException("relay-guest-disconnected");
            }
            TcpClient candidate=Connect(destination,operation);
            var activation=new object();
            bool ready=false,committed=false;
            var worker=new Thread(()=>{
                lock(activation){while(!ready)Monitor.Wait(activation);}
                if(committed)Read(candidate,false);
            }){IsBackground=true};
            try{
                // Start the reader before publication, but don't let it forward until commit.
                worker.Start();
                lock(gate){
                    RequireOpen();
                    if(guest==null)throw new InvalidOperationException("relay-guest-disconnected");
                    if(!peerMatches(candidate,destination.Pid,destination.Created))
                        throw new IOException("relay-target-identity-changed");
                    long next=checked(epoch+1);
                    try{save(new{epoch=next,operation=operation.ToString("N"),target=destination.Describe()});}
                    catch(IOException error){throw new IOException("relay-receipt-write-failed",error);}
                    catch(UnauthorizedAccessException error){throw new IOException("relay-receipt-write-failed",error);}
                    var previous=upstream;
                    upstream=candidate;confirmed=destination;epoch=next;lastOperation=operation;
                    committed=true;
                    Close(previous);
                }
            }finally{
                if(!committed)Close(candidate);
                lock(activation){ready=true;Monitor.Pulse(activation);}
            }
        }
        return "applied";
    }

    TcpClient Connect(HotRelayTarget target,Guid operation){
        var client=new TcpClient(AddressFamily.InterNetwork){NoDelay=true,SendTimeout=Timeout};
        try{
            var pending=client.BeginConnect(IPAddress.Loopback,target.Port,null,null);
            using(var wait=pending.AsyncWaitHandle){
                if(!wait.WaitOne(Timeout))throw new IOException("relay-target-timeout");
                client.EndConnect(pending);
            }
            long deadline=Environment.TickCount&0xffffffffL;
            while(!peerMatches(client,target.Pid,target.Created)){
                if(((Environment.TickCount-deadline)&0xffffffffL)>=Timeout)
                    throw new IOException("relay-target-identity-mismatch");
                if(disposed)throw new ObjectDisposedException("HotNetworkRelay");
                Thread.Sleep(20);
            }
            if(target.Kind=="switch"){
                var proof=new byte[20];
                ReadExact(client.GetStream(),proof,0,proof.Length);
                var expected=new byte[20];
                operation.ToByteArray().CopyTo(expected,4);
                for(int i=0;i<proof.Length;i++)if(proof[i]!=expected[i])
                    throw new IOException("relay-admission-mismatch");
            }
            return client;
        }catch{Close(client);throw;}
    }

    void Accept(){
        while(!disposed){
            TcpClient client;
            try{client=listener.AcceptTcpClient();}
            catch(SocketException){return;}
            catch(ObjectDisposedException){return;}
            bool handedOff=false;
            try{
                if(!haveGuestIdentity.Wait(20000)||disposed)continue;
                lock(gate){
                    if(disposed||guest!=null||!peerMatches(client,guestPid,guestCreated))continue;
                    client.NoDelay=true;client.SendTimeout=Timeout;
                    guest=client;
                    try{
                        new Thread(()=>Read(client,true)){IsBackground=true}.Start();
                        handedOff=true;
                    }finally{if(!handedOff)guest=null;}
                }
            }catch(SocketException){}
             catch(ObjectDisposedException){}
             catch(System.ComponentModel.Win32Exception){}
            finally{if(!handedOff)Close(client);}
        }
    }

    void Read(TcpClient source,bool fromGuest){
        try{
            var stream=source.GetStream();
            while(!disposed){
                stream.ReadTimeout=System.Threading.Timeout.Infinite;
                int first=stream.ReadByte();
                if(first<0)return;
                long route,link;
                lock(gate){
                    if(!ReferenceEquals(source,fromGuest?guest:upstream))return;
                    route=epoch;link=cableEpoch;
                }
                stream.ReadTimeout=Timeout;
                var header=new byte[4];header[0]=(byte)first;
                ReadExact(stream,header,1,3);
                uint length=((uint)header[0]<<24)|((uint)header[1]<<16)|((uint)header[2]<<8)|header[3];
                if(length<14||length>MaxFrame)return;
                var frame=new byte[length+4];
                Buffer.BlockCopy(header,0,frame,0,4);
                ReadExact(stream,frame,4,(int)length);
                lock(gate){
                    if(!ReferenceEquals(source,fromGuest?guest:upstream))return;
                    var destination=fromGuest?upstream:guest;
                    if(!cable||link!=cableEpoch||route!=epoch||destination==null)continue;
                    try{destination.GetStream().Write(frame,0,frame.Length);}
                    catch(IOException){Disconnect(destination,!fromGuest);}
                    catch(SocketException){Disconnect(destination,!fromGuest);}
                    catch(InvalidOperationException){Disconnect(destination,!fromGuest);}
                }
            }
        }catch(IOException){}
         catch(SocketException){}
         catch(InvalidOperationException){}
        finally{lock(gate)Disconnect(source,fromGuest);}
    }

    static void ReadExact(Stream stream,byte[] buffer,int offset,int size){
        var timer=System.Diagnostics.Stopwatch.StartNew();
        while(size>0){
            int remaining=Timeout-(int)timer.ElapsedMilliseconds;
            if(remaining<=0)throw new IOException("relay-frame-timeout");
            stream.ReadTimeout=remaining;
            int length=stream.Read(buffer,offset,size);
            if(length==0)throw new EndOfStreamException();
            offset+=length;size-=length;
        }
    }

    void Disconnect(TcpClient connection,bool fromGuest){
        if(fromGuest&&ReferenceEquals(connection,guest))guest=null;
        if(!fromGuest&&ReferenceEquals(connection,upstream))upstream=null;
        Close(connection);
    }

    static void Close(TcpClient connection){
        if(connection==null)return;
        try{var socket=connection.Client;if(socket!=null)socket.Shutdown(SocketShutdown.Both);}
        catch(SocketException){}
        catch(ObjectDisposedException){}
        finally{connection.Close();}
    }

    void RequireOpen(){if(disposed)throw new ObjectDisposedException("HotNetworkRelay");}

    public void Dispose(){
        lock(gate){
            if(disposed)return;
            disposed=true;
            listener.Stop();
            haveGuestIdentity.Set();
            Close(guest);Close(upstream);guest=null;upstream=null;
        }
        accepting.Join();
        haveGuestIdentity.Dispose();
    }
}

sealed class HotRelayReceipt {
    readonly string path;
    readonly JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=8192};

    internal HotRelayReceipt(string path){this.path=Path.GetFullPath(path);}

    // A replacement is published only on the same volume. An I/O failure
    // leaves the previous route live and its receipt readable.
    internal void Save(object value){
        SwitchDhcpPath.Check(path);
        string temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        bool created=false;
        try{
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                created=true;
                var bytes=System.Text.Encoding.UTF8.GetBytes(json.Serialize(value)+"\n");
                stream.Write(bytes,0,bytes.Length);
                stream.Flush(true);
            }
            if(File.Exists(path))File.Replace(temporary,path,null);
            else File.Move(temporary,path);
        }finally{
            if(created&&File.Exists(temporary)){try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}}
        }
    }
}
