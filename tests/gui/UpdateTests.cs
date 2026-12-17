using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using QemuM.Update;

static class UpdateTests {
    static int count;
    static void Check(bool value,string text){if(!value)throw new Exception(text);count++;}
    static void Reject(Action action,string text){bool failed=false;try{action();}catch(IOException){failed=true;}Check(failed,text);}
    static string Make(string root,string version,string extra=null,bool corrupt=false,string body=null,int build=0){
        string zip=Path.Combine(root,Guid.NewGuid().ToString("N")+".zip");
        byte[] content=Encoding.UTF8.GetBytes("test executable "+version+(body??""));
        string hash;using(var stream=new MemoryStream(content))hash=Core.Hash(stream);
        var package=new Package{schema=1,min_launcher_protocol=1,channel="alpha",version=version,build=build,entrypoint="App.exe",
            files=new Dictionary<string,string>{{"App.exe",corrupt?new string('0',64):hash}}};
        using(var archive=ZipFile.Open(zip,ZipArchiveMode.Create)){
            using(var stream=archive.CreateEntry("App.exe").Open())stream.Write(content,0,content.Length);
            using(var writer=new StreamWriter(archive.CreateEntry("package.json").Open(),new UTF8Encoding(false)))writer.Write(new JavaScriptSerializer().Serialize(package));
            if(extra!=null)using(var writer=new StreamWriter(archive.CreateEntry(extra).Open()))writer.Write("extra");
        }
        return zip;
    }
    const string RepairVersion="0.1.0-alpha.7";
    static Feed RepairFeed(string zip,int build=5){
        return new Feed{schema=1,min_launcher_protocol=1,version=RepairVersion,build=build,channel="alpha",
            sha256=Core.Hash(zip),url=Core.Repository+"/releases/download/v"+RepairVersion+"/fixture.zip"};
    }
    static string RepairFixture(string parent,string name,string zip){
        string root=Path.Combine(parent,name);
        Directory.CreateDirectory(root);
        Core.Activate(root,Core.Stage(zip,Core.Hash(zip),root));
        Core.AtomicJson(Path.Combine(root,"runtime.json"),new RuntimeSettings());
        Directory.CreateDirectory(Path.Combine(root,"data"));
        File.WriteAllText(Path.Combine(root,"data","fixture-disk.txt"),"KEEP ORIGINAL DATA");
        return root;
    }
    static string RepairTarget(string root){return Path.Combine(root,"versions",RepairVersion);}
    static string RepairJournal(string root){return Path.Combine(root,"repair.json");}
    static string Quarantine(string root,RepairIntent state){return Path.Combine(root,"repairs",state.id,"damaged");}
    static void CheckFixtureData(string root){
        Check(File.ReadAllText(Path.Combine(root,"data","fixture-disk.txt"))=="KEEP ORIGINAL DATA","repair preserves fixture VM data");
    }
    static void DamagedRepairTests(string parent){
        string original=Make(parent,RepairVersion,build:5);
        var feed=RepairFeed(original);
        string root=RepairFixture(parent,"repair-extra",original);
        string target=RepairTarget(root);
        string extra=Path.Combine(target,"stand-library-ui.json");
        File.WriteAllText(extra,"KEEP EXTRA FILE");
        string activeHash=Core.Hash(Path.Combine(root,"active.json"));
        Reject(()=>Core.VerifyDirectory(target),"strict launch rejects extra file");
        Reject(()=>Core.RepairSameVersion(root,original,feed.sha256,expectedFeed:feed),"ordinary reinstall still rejects damaged folder");
        Reject(()=>Core.RepairDamagedVersion(root,original,RepairFeed(original,6)),"explicit repair rejects archive build that differs from feed");
        var wrongHash=RepairFeed(original);wrongHash.sha256=new string('0',64);
        Reject(()=>Core.RepairDamagedVersion(root,original,wrongHash),"explicit repair rejects a bad ZIP checksum");
        var wrongSource=RepairFeed(original);wrongSource.url="https://example.invalid/fixture.zip";
        Reject(()=>Core.RepairDamagedVersion(root,original,wrongSource),"explicit repair rejects an unknown package source");
        using(Core.Lock(root,"running.lock"))
            Reject(()=>Core.RepairDamagedVersion(root,original,feed),"repair refuses while manager lock is held");
        using(Core.Lock(root,"update.lock"))
            Reject(()=>Core.RepairDamagedVersion(root,original,feed),"repair refuses while update lock is held");
        Check(File.Exists(extra)&&!File.Exists(RepairJournal(root)),"refusals leave active directory and journal unchanged");
        Core.RepairDamagedVersion(root,original,feed);
        var state=Core.Read<RepairIntent>(RepairJournal(root));
        string saved=Quarantine(root,state);
        Check(state.old_manifest==state.new_manifest&&Core.VerifyDirectory(target).build==5,"same manifest still replaces damaged folder");
        Check(File.ReadAllText(Path.Combine(saved,"stand-library-ui.json"))=="KEEP EXTRA FILE","original folder is quarantined intact");
        Core.RepairDamagedVersion(root,original,feed);
        Check(Core.Read<RepairIntent>(RepairJournal(root)).id==state.id,"repeat resumes the same verified transaction");
        Reject(()=>Core.Rollback(root,RepairVersion),"failed repair cannot roll back to a damaged copy");
        Reject(()=>Core.RecoverRepair(root),"failed first start blocks automatic retry");
        Check(Core.Read<RepairIntent>(RepairJournal(root)).start_failed&&Directory.Exists(saved),"failed start and backup are retained");
        Core.RepairDamagedVersion(root,original,feed);
        var retry=Core.Read<RepairIntent>(RepairJournal(root));
        Check(retry.id!=state.id&&Directory.Exists(saved)&&Directory.Exists(Quarantine(root,retry)),"explicit retry keeps both prior folders");
        Core.CompleteRepair(root,RepairVersion);
        Check(!File.Exists(RepairJournal(root))&&File.Exists(Path.Combine(root,"repairs",retry.id,"receipt.json")),"successful readiness completes the journal");
        Check(Core.Hash(Path.Combine(root,"active.json"))==activeHash,"same-version recovery keeps active metadata");
        CheckFixtureData(root);

        string changed=RepairFixture(parent,"repair-changed",original);
        string changedExe=Path.Combine(RepairTarget(changed),"App.exe");
        File.WriteAllText(changedExe,"fixture mismatch");
        Core.RepairDamagedVersion(changed,original,feed);
        var changedState=Core.Read<RepairIntent>(RepairJournal(changed));
        Check(File.ReadAllText(Path.Combine(Quarantine(changed,changedState),"App.exe"))=="fixture mismatch","modified file retained only in quarantine");
        Core.CompleteRepair(changed,RepairVersion);

        string busy=RepairFixture(parent,"repair-busy-file",original);
        string busyExtra=Path.Combine(RepairTarget(busy),"held.txt");
        File.WriteAllText(busyExtra,"KEEP OPEN FILE");
        using(var open=new FileStream(busyExtra,FileMode.Open,FileAccess.Read,FileShare.Read)){
            Reject(()=>Core.RepairDamagedVersion(busy,original,feed),"open file prevents moving application folder");
            Check(File.Exists(busyExtra)&&File.Exists(RepairJournal(busy)),"blocked rename leaves original and resumable journal");
        }
        var busyState=Core.Read<RepairIntent>(RepairJournal(busy));
        Core.RepairDamagedVersion(busy,original,feed);
        Check(Core.VerifyDirectory(RepairTarget(busy)).build==5&&File.Exists(Path.Combine(Quarantine(busy,busyState),"held.txt")),
            "retry after closing file resumes verified repair");
        Core.CompleteRepair(busy,RepairVersion);
        CheckFixtureData(busy);

        foreach(bool firstMoveDone in new[]{false,true}){
            string interrupted=RepairFixture(parent,firstMoveDone?"repair-after-move":"repair-before-move",original);
            string interruptedTarget=RepairTarget(interrupted);
            File.Delete(Path.Combine(interruptedTarget,"App.exe"));
            string id=Guid.NewGuid().ToString("N");
            Core.Stage(original,feed.sha256,interrupted,preparedId:id);
            var intent=new RepairIntent{schema=2,id=id,version=RepairVersion,package_sha256=feed.sha256,
                old_manifest=Core.Hash(Path.Combine(interruptedTarget,"package.json")),
                new_manifest=Core.Hash(Path.Combine(interrupted,"staging","repair-"+id,"package.json"))};
            Core.AtomicJson(RepairJournal(interrupted),intent);
            string quarantine=Quarantine(interrupted,intent);
            if(firstMoveDone){
                Directory.CreateDirectory(Path.GetDirectoryName(quarantine));
                Directory.Move(interruptedTarget,quarantine);
                Directory.CreateDirectory(interruptedTarget);
                Reject(()=>Core.RecoverRepair(interrupted),"recovery refuses to replace an unexpected destination");
                Directory.Delete(interruptedTarget);
            }
            using(Core.Lock(interrupted,"running.lock"))
            using(Core.Lock(interrupted,"update.lock")){
                Check(Core.RecoverRepair(interrupted)&&Core.VerifyDirectory(interruptedTarget).build==5,
                    firstMoveDone?"recovery completes after first move":"recovery completes before first move");
                Check(Directory.Exists(quarantine)&&!File.Exists(Path.Combine(quarantine,"App.exe")),"missing-file copy is preserved");
                Core.CompleteRepair(interrupted,RepairVersion);
            }
            CheckFixtureData(interrupted);
        }

        string badMetadata=RepairFixture(parent,"repair-bad-metadata",original);
        Core.AtomicJson(Path.Combine(badMetadata,"active.json"),new Active{schema=1,current="../outside"});
        Reject(()=>Core.RepairDamagedVersion(badMetadata,original,feed),"repair refuses a path outside the versions layout");
        Check(Directory.Exists(RepairTarget(badMetadata))&&!File.Exists(RepairJournal(badMetadata)),"invalid metadata leaves version untouched");
    }
    static void Main(string[] args){
        string root=Path.Combine(args[0],"update-"+Guid.NewGuid().ToString("N").Substring(0,12));Directory.CreateDirectory(root);
        try{
            Check(Core.Compare("0.1.0-alpha.10","0.1.0-alpha.2")>0,"numeric prerelease comparison");
            Check(Core.Compare("1.0.0-alpha.1","0.99.0-alpha.99")>0,"numeric major comparison");
            Check(Core.CompareBuild("0.1.0-alpha.4",2,"0.1.0-alpha.4",0)>0,"patch build upgrades a legacy manifest without changing version");
            Check(Core.CompareBuild("0.1.0-alpha.4",1,"0.1.0-alpha.4",2)<0,"older same-version build is a downgrade");
            Check(Core.CompareBuild("0.1.0-alpha.5",0,"0.1.0-alpha.4",999)>0,"next normal release outranks a patched earlier version");
            string[] ordered={"0.1.0-alpha.7","0.1.0-alpha.8","0.2.0","0.9.9","0.10.0",
                              "1.0.0-alpha.9","1.0.0-beta.1","1.0.0-rc.2","1.0.0-rc.10","1.0.0","1.0.1"};
            for(int i=1;i<ordered.Length;i++)
                Check(Core.CompareBuild(ordered[i],0,ordered[i-1],999)>0,"version order "+ordered[i]);
            var patchFeed=new Feed{schema=1,min_launcher_protocol=1,channel="alpha",version="0.1.0-alpha.4",build=2,url="https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.4/patch.zip",sha256=new string('a',64)};
            Core.ValidateFeed(patchFeed);
            Action<string,string,long> fetch=(url,path,limit)=>{
                if(url==Core.PatchChannel)File.WriteAllText(path,new JavaScriptSerializer().Serialize(patchFeed));
                else if(url==Core.Api)File.WriteAllText(path,"[{\"tag_name\":\"v0.1.0-alpha.5\",\"draft\":false,\"assets\":[{\"name\":\"update.json\",\"browser_download_url\":\"https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.5/update.json\"}]}]");
                else File.WriteAllText(path,new JavaScriptSerializer().Serialize(new Feed{schema=1,min_launcher_protocol=1,channel="alpha",version="0.1.0-alpha.5",url="https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.5/app.zip",sha256=new string('b',64)}));
            };
            Check(Core.Latest(root,fetch).version=="0.1.0-alpha.5","normal release remains discoverable after patch channel introduction");
            Action<string,string,long> onlyPatch=(url,path,limit)=>{File.WriteAllText(path,url==Core.Api?"[]":new JavaScriptSerializer().Serialize(patchFeed));};
            Check(Core.Latest(root,onlyPatch).build==2,"patch discovered without a separate release");
            Reject(()=>Core.Latest(root,(url,path,limit)=>File.WriteAllText(path,"null")),"broken channel cannot silently fall back to an old release");
            var roadmap=new Feed{schema=1,min_launcher_protocol=1,channel="alpha",version="0.2.0",build=15,
                url="https://github.com/ivan22822/QemuM/releases/download/v0.2.0/app.zip",sha256=new string('c',64)};
            Check(Core.Latest(root,(url,path,limit)=>{
                if(url==Core.PatchChannel)File.WriteAllText(path,new JavaScriptSerializer().Serialize(roadmap));
                else fetch(url,path,limit);
            }).version=="0.2.0","current feed outranks legacy releases");
            bool networkFailed=false;try{Core.Latest(root,(url,path,limit)=>{throw new System.Net.WebException("fixture network failure");});}catch(System.Net.WebException){networkFailed=true;}Check(networkFailed,"network errors are surfaced instead of advertising stale metadata");
            foreach(string url in new[]{"https://example.invalid/app.zip","http://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.4/app.zip","https://github.com/another/repo/releases/download/v0.1.0-alpha.4/app.zip","https://github.com/ivan22822/QemuM/releases/download/v0.1.0-alpha.3/app.zip"}){
                string previous=patchFeed.url;patchFeed.url=url;Reject(()=>Core.ValidateFeed(patchFeed),"untrusted or mismatched patch URL");patchFeed.url=previous;
            }
            patchFeed.build=-1;Reject(()=>Core.ValidateFeed(patchFeed),"negative patch build");patchFeed.build=2;
            Core.MatchFeed(new Package{version=patchFeed.version,build=2,min_launcher_protocol=1},patchFeed);
            Reject(()=>Core.MatchFeed(new Package{version=patchFeed.version,build=1,min_launcher_protocol=1},patchFeed),"package cannot claim a different build than the feed");
            var incompatible=new Package{schema=1,channel="stable",min_launcher_protocol=1,version="0.1.0-alpha.1",entrypoint="App.exe",files=new Dictionary<string,string>{{"App.exe",new string('0',64)}}};
            Reject(()=>Core.Validate(incompatible),"wrong channel");
            incompatible.channel="alpha";incompatible.min_launcher_protocol=2;
            Reject(()=>Core.Validate(incompatible),"new launcher protocol required");
            incompatible.min_launcher_protocol=1;incompatible.schema=2;
            Reject(()=>Core.Validate(incompatible),"unknown package schema");
            Reject(()=>{using(var source=new MemoryStream(new byte[10]))using(var target=new MemoryStream())Core.CopyBounded(source,target,1);},"lying archive size");
            Reject(()=>{using(var source=new MemoryStream(new byte[1]))using(var target=new MemoryStream())Core.CopyBounded(source,target,10);},"truncated archive entry");
            foreach(string invalid in new[]{"../bad","1.0","1.0.0-rc.0","1.0.0-beta.01","1.0.0\n","01.0.0-alpha.1","1.0.0-alpha.9999999"})Reject(()=>Core.Version(invalid),"invalid version "+invalid);
            foreach(string path in new[]{"../outside","/root","a\\b","a/../b","NUL.txt","a:file","a.","a//b"})Reject(()=>Core.Relative(path),"unsafe path "+path);
            string data=Path.Combine(root,"data");Directory.CreateDirectory(data);File.WriteAllText(Path.Combine(data,"sentinel.txt"),"KEEP USER DATA");
            string stands=Path.Combine(data,"stands");Directory.CreateDirectory(stands);string stand=Path.Combine(stands,"fixture.json");File.WriteAllText(stand,"KEEP LOGICAL STAND");
            string snapshotState=Path.Combine(data,"snapshot-state","test-fixture");Directory.CreateDirectory(snapshotState);string snapshotCatalog=Path.Combine(snapshotState,"catalog.json"),snapshotJournal=Path.Combine(snapshotState,"operation.json");File.WriteAllText(snapshotCatalog,"KEEP SNAPSHOT CATALOG");File.WriteAllText(snapshotJournal,"KEEP PENDING SNAPSHOT JOURNAL");
            string first=Make(root,"0.1.0-alpha.1");
            Reject(()=>Core.Stage(first,new string('0',64),root),"bad download hash");
            var one=Core.Stage(first,Core.Hash(first),root);Core.Activate(root,one);
            Check(Core.Current(root).current==one.version,"first activation");
            string bootstrap=Path.Combine(root,"bootstrap-source.exe"),bootstrapTarget=Path.Combine(root,"QemuM.exe");File.WriteAllText(bootstrap,"NEW BOOTSTRAP");File.WriteAllText(bootstrapTarget,"OLD BOOTSTRAP");Core.RefreshBootstrap(root,bootstrap);
            Check(File.ReadAllText(bootstrapTarget)=="NEW BOOTSTRAP"&&Directory.GetFiles(Path.Combine(root,"launcher-backups")).Any(path=>File.ReadAllText(path)=="OLD BOOTSTRAP"),"atomic bootstrap refresh retains previous loader");
            Reject(()=>Core.RefreshBootstrap(root,bootstrap,new string('0',64)),"bootstrap refresh checks the pinned package hash before replacing code");
            byte[] activeBefore=File.ReadAllBytes(Path.Combine(root,"active.json"));
            string standRuntime=Path.Combine(data,"stand-runtime",new string('1',32)+".json");Directory.CreateDirectory(Path.GetDirectoryName(standRuntime));File.WriteAllText(standRuntime,"KEEP STAND JOURNAL");
            string standMarker=Path.Combine(data,"stand-runtime","active",new string('2',32)+".lock");Directory.CreateDirectory(Path.GetDirectoryName(standMarker));
            using(var lease=new FileStream(standMarker,FileMode.Create,FileAccess.ReadWrite,FileShare.ReadWrite)){
                lease.WriteByte(1);lease.Flush();
                Reject(()=>Core.AssertNoStandOperations(root),"running stand worker blocks updating even after the frontend exits");
                Reject(()=>Core.RepairSameVersion(root,first,Core.Hash(first)),"repair refuses an active stand operation before changing code");
                Reject(()=>Core.Rollback(root,one.version),"rollback also refuses an active stand operation");
            }
            Core.AssertNoStandOperations(root);File.Delete(standMarker);
            Check(!Core.RepairSameVersion(root,first,Core.Hash(first)),"identical package does not replace the current version");
            string wrongBuild=Make(root,one.version,body:"wrong build",build:1);patchFeed.version=one.version;patchFeed.url="https://github.com/ivan22822/QemuM/releases/download/v"+one.version+"/patch.zip";
            Reject(()=>Core.RepairSameVersion(root,wrongBuild,Core.Hash(wrongBuild),expectedFeed:patchFeed),"build mismatch rejected before replacing installed application");
            Check(Core.VerifyDirectory(Path.Combine(root,"versions",one.version)).build==0&&!File.Exists(Path.Combine(root,"repair.json")),"rejected patch preserves installed build and creates no repair intent");
            string patch=Make(root,one.version,body:"patch",build:2);Core.RepairSameVersion(root,patch,Core.Hash(patch),expectedFeed:patchFeed);
            Check(Core.VerifyDirectory(Path.Combine(root,"versions",one.version)).build==2,"same-version patch records its build in installed manifest");
            Check(Core.Rollback(root,one.version)&&Core.VerifyDirectory(Path.Combine(root,"versions",one.version)).build==0,"failed patch health restores legacy build number");
            string revised=Make(root,one.version,body:" revised");
            using(Core.Lock(root,"running.lock"))using(Core.Lock(root,"update.lock"))Check(Core.RepairSameVersion(root,revised,Core.Hash(revised)),"same numbered package can be explicitly reinstalled");
            Check(File.ReadAllBytes(Path.Combine(root,"active.json")).SequenceEqual(activeBefore),"same version repair preserves the active version and previous version");
            Check(Core.VerifyDirectory(Path.Combine(root,"versions",one.version)).version==one.version,"reinstalled package verified");
            Check(File.ReadAllText(Path.Combine(data,"sentinel.txt"))=="KEEP USER DATA"&&File.ReadAllText(snapshotJournal)=="KEEP PENDING SNAPSHOT JOURNAL","repair preserves data and snapshot recovery journal");
            Check(Core.RecoverRepair(root),"new package remains pending until health acknowledgement");
            Check(Core.Rollback(root,one.version),"failed startup restores prior build with the SAME version");
            Check(File.ReadAllText(stand)=="KEEP LOGICAL STAND","same-version repair and rollback preserve stand definitions");
            Check(Core.Hash(Path.Combine(root,"versions",one.version,"App.exe"))==one.files["App.exe"],"exact prior build returned");
            Core.RepairSameVersion(root,revised,Core.Hash(revised));
            var interrupted=Core.Read<RepairIntent>(Path.Combine(root,"repair.json"));
            Directory.Move(Path.Combine(root,"versions",one.version),Path.Combine(root,"staging","simulated-interrupted-new"));
            Check(!Core.RecoverRepair(root)&&Core.VerifyDirectory(Path.Combine(root,"versions",one.version)).files["App.exe"]==one.files["App.exe"],"missing current directory recovered from exact retained original");
            Core.RepairSameVersion(root,revised,Core.Hash(revised));Core.CompleteRepair(root,one.version);
            Check(!File.Exists(Path.Combine(root,"repair.json"))&&Directory.GetFiles(Path.Combine(root,"repairs"),"receipt.json",SearchOption.AllDirectories).Length>=3,"completed repair has receipts and no pending intent");
            Reject(()=>Core.RepairSameVersion(root,Make(root,"0.1.0-alpha.2"),Core.Hash(first)),"repair rejects wrong package hash");
            foreach(string extra in new[]{"../escaped.txt","APP.exe","unexpected.py"}){
                string bad=Make(root,"0.1.0-alpha.2",extra);Reject(()=>Core.Stage(bad,Core.Hash(bad),root),"reject malformed zip "+extra);
                Check(Core.Current(root).current==one.version,"failed stage leaves active");
            }
            string corrupt=Make(root,"0.1.0-alpha.2",null,true);Reject(()=>Core.Stage(corrupt,Core.Hash(corrupt),root),"file hash mismatch");
            string second=Make(root,"0.1.0-alpha.2");var two=Core.Stage(second,Core.Hash(second),root);Core.Activate(root,two);
            Check(Core.Current(root).previous==one.version,"previous pointer retained");
            Check(Core.Rollback(root,two.version),"rollback available");
            Check(Core.Current(root).current==one.version,"rollback selects previous");
            Check(File.ReadAllText(stand)=="KEEP LOGICAL STAND","ordinary upgrade and rollback preserve stand definitions");
            Check(File.ReadAllText(standRuntime)=="KEEP STAND JOURNAL","upgrade, same-version repair and rollback preserve stand runtime journals");
            Check(File.ReadAllText(Path.Combine(data,"sentinel.txt"))=="KEEP USER DATA","data preserved");
            Check(File.ReadAllText(snapshotCatalog)=="KEEP SNAPSHOT CATALOG"&&File.ReadAllText(snapshotJournal)=="KEEP PENDING SNAPSHOT JOURNAL","snapshot metadata survives version activation and rollback");
            Check(Directory.Exists(Path.Combine(root,"versions",two.version)),"old/new code retained");
            Check(!Core.Rollback(root,two.version),"stale rollback cannot override current");
            Reject(()=>Core.Activate(root,one),"no silent downgrade/reinstall");
            using(Core.Lock(root,"running.lock"))Reject(()=>{using(Core.Lock(root,"running.lock")){}},"exclusive running lock");
            string injected=Path.Combine(root,"versions",one.version,"unexpected.py");File.WriteAllText(injected,"not allowed");
            Reject(()=>Core.VerifyDirectory(Path.GetDirectoryName(injected)),"unexpected installed code rejected");File.Delete(injected);
            File.WriteAllText(Path.Combine(root,"versions",one.version,"App.exe"),"tampered");
            Reject(()=>Core.VerifyDirectory(Path.Combine(root,"versions",one.version)),"tampered executable rejected");
            DamagedRepairTests(root);
            File.WriteAllText(Path.Combine(args[0],"update-results.json"),"{\"passed\":"+count+"}");
        }catch(Exception error){File.WriteAllText(Path.Combine(args[0],"update-error.txt"),error.ToString());Environment.ExitCode=1;}
        // Fixtures remain under ignored build/test-results for inspection.
    }
}
