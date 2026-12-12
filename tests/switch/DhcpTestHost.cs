using System;
using System.Linq;
using System.Web.Script.Serialization;

// Test-only host exercises the production Ethernet and DHCP code without Windows named pipes.
static class DhcpTestHost {
    static int Main(string[] args){
        try{
            int[] ports=args.Length>1?args[1].Split(',').Select(Int32.Parse).ToArray():null;
            string policies=args.Length>2?args[2]:"a10;a20;t10,20";
            int[] segments=args.Length>3?args[3].Split(',').Select(Int32.Parse).ToArray():new[]{10,20};
            int count=ports==null?3:ports.Length;
            using(var dhcp=new SwitchDhcp(args[0],segments))
            using(var network=new LocalSwitch(count,requested:ports,vlans:SwitchService.ParseVlans(policies,count),
                configuredSegments:segments,segmentService:dhcp.Frame,dhcpVlans:dhcp.Vlans)){
                var json=new JavaScriptSerializer();
                Console.WriteLine(json.Serialize(network.Status(dhcp.Status())));
                string line;
                while((line=Console.ReadLine())!=null&&line!="quit"){
                    if(line=="status")Console.WriteLine(json.Serialize(network.Status(dhcp.Status())));
                    else if(line.StartsWith("move ",StringComparison.Ordinal)){
                        int[] numbers=line.Substring(5).Split(' ').Select(Int32.Parse).ToArray();
                        Console.WriteLine(json.Serialize(new{move=network.MoveAccess(numbers[0],numbers[1],numbers[2],numbers[3])}));
                    }else return 2;
                }
                return line==null||line=="quit"?0:2;
            }
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
