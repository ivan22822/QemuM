using System;
using System.Linq;
using System.Web.Script.Serialization;

// Test-only host for environments that restrict Windows named pipes.
static class VlanTestHost {
    static int Main(string[] args) {
        try {
            var ports=args[0].Split(',').Select(Int32.Parse).ToArray();
            using(var network=new LocalSwitch(ports.Length,false,null,ports,SwitchService.ParseVlans(args[1],ports.Length))){
                var json=new JavaScriptSerializer();
                Console.WriteLine(json.Serialize(network.Status()));
                string line;
                while((line=Console.ReadLine())!=null){
                    if(line!="status")return 2;
                    Console.WriteLine(json.Serialize(network.Status()));
                }
            }
            return 0;
        }catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
