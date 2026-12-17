using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

// The relay owns only its diskless child. A private Windows job also cleans up on relay exit.
sealed class HotRelayNat : IDisposable {
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern IntPtr CreateJobObject(IntPtr attributes,string name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(IntPtr job,int kind,byte[] data,int length);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    IntPtr job;
    Process child;
    internal readonly HotRelayTarget Target;
    internal readonly Guid Operation;
    internal readonly Stopwatch Age=Stopwatch.StartNew();

    internal HotRelayNat(int guestPid,long created,Guid operation,bool external=false,string rules=""){
        // Only canonical loopback forwards. Never pass a caller's QEMU options through.
        string user="user,id=nat,restrict="+(external?"off":"on");
        if(!String.IsNullOrEmpty(rules)){
            if(!external||rules.Length>2048)throw new IOException("nat-rules-invalid");
            foreach(string rule in rules.Split(';')){
                var match=System.Text.RegularExpressions.Regex.Match(rule,@"\A(tcp|udp):127\.0\.0\.1:([1-9][0-9]{0,4})-:([1-9][0-9]{0,4})\z");
                if(!match.Success||Int32.Parse(match.Groups[2].Value)>65535||Int32.Parse(match.Groups[3].Value)>65535)
                    throw new IOException("nat-rule-invalid");
                user+=",hostfwd="+rule;
            }
        }
        string exe;
        using(var guest=Process.GetProcessById(guestPid)){
            if(guest.StartTime.ToUniversalTime().ToFileTimeUtc()!=created)throw new IOException("nat-owner-changed");
            exe=guest.MainModule.FileName;
        }
        if(!String.Equals(Path.GetFileName(exe),"qemu-system-x86_64.exe",StringComparison.OrdinalIgnoreCase))
            throw new IOException("nat-unsupported-guest");
        int port;
        var listener=new TcpListener(IPAddress.Loopback,0);
        try{listener.Start();port=((IPEndPoint)listener.LocalEndpoint).Port;}
        finally{listener.Stop();}
        Operation=operation;
        try{
            job=CreateJobObject(IntPtr.Zero,null);
            // x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION, BasicLimitInformation.LimitFlags
            var limits=new byte[144];
            BitConverter.GetBytes(0x2000).CopyTo(limits,16);
            if(IntPtr.Size!=8||job==IntPtr.Zero||!SetInformationJobObject(job,9,limits,limits.Length))
                throw new IOException("nat-job-unavailable");
            // No guest CPU or RAM workload. Keep both helpers affordable during a NAT handover.
            string args="-name qemum-nat-"+operation.ToString("N")+" -no-user-config -machine none -accel tcg,tb-size=4 -m 16M -nodefaults -display none -monitor none -serial none"+
                " -netdev "+user+" -netdev hubport,id=router,hubid=0,netdev=nat"+
                " -netdev socket,id=tcp,listen=127.0.0.1:"+port+" -netdev hubport,id=edge,hubid=0,netdev=tcp";
            child=Process.Start(new ProcessStartInfo(exe,args){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Path.GetDirectoryName(exe)});
            if(!AssignProcessToJobObject(job,child.Handle))throw new IOException("nat-job-attach");
            Target=new HotRelayTarget(operation,"nat",port,child.Id,child.StartTime.ToUniversalTime().ToFileTimeUtc());
        }catch{Dispose();throw;}
    }
    internal bool Exited { get { return child==null||child.HasExited; } }
    public void Dispose(){
        if(job!=IntPtr.Zero){CloseHandle(job);job=IntPtr.Zero;}
        if(child!=null){
            try{if(!child.WaitForExit(300))child.Kill();}
            catch(InvalidOperationException){}
            finally{child.Dispose();child=null;}
        }
    }
}
