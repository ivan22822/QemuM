using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Web.Script.Serialization;

static class DashboardCableTests {
    static void Frame(TcpClient client,byte tag){
        byte[] frame=new byte[18];frame[3]=14;frame[17]=tag;
        client.GetStream().Write(frame,0,frame.Length);
    }
    static void Receive(TcpClient client,byte tag){
        client.ReceiveTimeout=3000;
        var stream=client.GetStream();
        for(int i=0;i<18;i++){
            int b=stream.ReadByte();
            if(b<0||(i==17&&b!=tag))throw new Exception("unexpected frame");
        }
    }
    static void Main(){
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try{
            int writes=0,port=((IPEndPoint)listener.LocalEndpoint).Port;
            using(var relay=new HotNetworkRelay(o=>writes++,0,(c,p,t)=>true))
            using(var guest=new TcpClient()){
                relay.AuthorizeGuest(1,1);
                guest.Connect(IPAddress.Loopback,relay.Port);
                var json=new JavaScriptSerializer();
                if(!SpinWait.SpinUntil(()=>json.Serialize(relay.Status()).Contains("\"guest_connected\":true"),3000))
                    throw new Exception("guest absent");
                relay.Move(Guid.NewGuid(),0,new HotRelayTarget(Guid.NewGuid(),"nat",port,2,2));
                using(var peer=listener.AcceptTcpClient()){
                    Frame(guest,1);Receive(peer,1);
                    relay.Cable(1,0,false);
                    Frame(guest,2);Frame(peer,3);Thread.Sleep(250);
                    if(peer.Available!=0||guest.Available!=0)throw new Exception("traffic while down");
                    try{relay.Cable(1,0,true);throw new Exception("stale accepted");}catch(IOException){}
                    relay.Cable(1,1,true);
                    Frame(peer,4);Receive(guest,4);
                    Frame(guest,5);Receive(peer,5);
                    if(writes!=1)throw new Exception("unexpected route mutation");
                }
            }
        }finally{listener.Stop();}
        Console.WriteLine("Cable PASS: bidirectional block, stale command, resume, one route");
    }
}
