using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

sealed class StandIpv4Dialog : MotionDialog {
    readonly ThemedSelector mode=Theme.Combo("Вручную","DHCPv4","DHCPv4 с резервированием");
    readonly FieldInput subnet=Theme.Input(),server=Theme.Input(),first=Theme.Input(),last=Theme.Input();
    readonly ThemedEditor reservations=Theme.Editor();
    readonly Label error=Theme.Label("",9,Theme.Red);
    readonly Control[] dhcpRows;
    readonly Control reservationRow,errorRow;
    readonly ScrollSurface scroll;
    internal object Value{get;private set;}

    internal StandIpv4Dialog(string area,object original){
        Text="Адресация IPv4";
        Theme.Form(this,720,680);
        MinimumSize=new Size(500,420);
        mode.AccessibleName="Режим адресации";
        subnet.AccessibleName="Подсеть IPv4";subnet.Placeholder="10.38.1.0/24";
        server.AccessibleName="Адрес службы";server.Placeholder="10.38.1.1";
        first.AccessibleName="Первый адрес пула";first.Placeholder="10.38.1.10";
        last.AccessibleName="Последний адрес пула";last.Placeholder="10.38.1.50";
        reservations.AccessibleName="Резервирования MAC и IPv4";
        reservations.Height=112;
        reservations.Text=String.Join(Environment.NewLine,J.A(J.V(original,"reservations"))
            .Select(row=>J.S(row,"mac")+" "+J.S(row,"ip")));
        subnet.Text=J.S(original,"subnet");server.Text=J.S(original,"server");
        first.Text=J.S(original,"pool_start");last.Text=J.S(original,"pool_end");

        var fields=Theme.Fields();
        scroll=new ScrollSurface(fields);
        error.AccessibleName="Ошибка адресации IPv4";errorRow=Theme.Row(fields,"",error,true);
        Theme.Row(fields,"Режим адресации",mode,true);
        dhcpRows=new[]{
            Theme.Row(fields,"Подсеть IPv4 (CIDR)",subnet),
            Theme.Row(fields,"Адрес службы DHCPv4",server),
            Theme.Row(fields,"Первый адрес пула",first),
            Theme.Row(fields,"Последний адрес пула",last)
        };
        reservationRow=Theme.Row(fields,"Резервирования · MAC и IPv4 через пробел",reservations,true);
        Theme.Row(fields,"",Theme.Label("После смены VLAN время получения адреса зависит от DHCP-клиента гостя. Может потребоваться обновить аренду в гостевой ОС.",9,Theme.Muted),true);
        string configured=J.S(original,"mode","manual");
        mode.SelectedIndex=configured=="dhcp-reserved"?2:configured=="dhcp"?1:0;
        mode.SelectedIndexChanged+=(s,e)=>UpdateFields();
        UpdateFields();

        var buttons=Theme.Flow();
        buttons.Controls.Add(Theme.Button("Отмена",Close));
        buttons.Controls.Add(Theme.Button("Применить к черновику",Apply,true));
        Theme.AuxiliaryDialog(this,scroll,buttons,Text,area);
    }

    void UpdateFields(){
        foreach(var row in dhcpRows)row.Visible=mode.SelectedIndex>0;
        reservationRow.Visible=mode.SelectedIndex==2;
        error.Text="";
        errorRow.Visible=false;
        scroll.PerformLayout();
    }

    void Apply(){
        try{
            Value=mode.SelectedIndex==0?null:ReadScope();
            DialogResult=DialogResult.OK;
            Close();
        }catch(FormatException failure){
            error.Text=failure.Message;
            errorRow.Visible=true;
            scroll.PerformLayout();
            scroll.ScrollOffset=0;
        }
    }

    Dictionary<string,object> ReadScope(){
        string network=subnet.Text.Trim();
        string[] cidr=network.Split('/');
        int prefix;
        if(cidr.Length!=2||!Regex.IsMatch(cidr[1],@"^[0-9]{1,2}$")||
            !Int32.TryParse(cidr[1],out prefix)||prefix<1||prefix>30)
            throw new FormatException("Укажи подсеть в формате IPv4/CIDR, например 10.38.1.0/24.");
        uint networkIp=ParseIp(cidr[0],"Подсеть"),mask=UInt32.MaxValue<<(32-prefix);
        if((networkIp&mask)!=networkIp)throw new FormatException("В поле подсети нужен адрес сети, например 10.38.1.0/24.");
        uint broadcast=networkIp|~mask;
        Func<string,string,uint> host=(text,label)=>{
            uint ip=ParseIp(text,label);
            if(ip<=networkIp||ip>=broadcast)throw new FormatException(label+": укажи адрес узла внутри подсети.");
            return ip;
        };
        uint serverIp=host(server.Text,"Адрес службы"),start=host(first.Text,"Первый адрес пула"),end=host(last.Text,"Последний адрес пула");
        if(start>end)throw new FormatException("Первый адрес пула должен быть меньше или равен последнему.");

        var data=J.O("mode",mode.SelectedIndex==2?"dhcp-reserved":"dhcp","subnet",network,
            "server",server.Text.Trim(),"pool_start",first.Text.Trim(),"pool_end",last.Text.Trim());
        var occupied=new HashSet<uint>{serverIp};
        if(mode.SelectedIndex==2){
            var rows=new List<object>();
            var macs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string line in reservations.Text.Replace("\r\n","\n").Split('\n')){
                if(String.IsNullOrWhiteSpace(line))continue;
                string[] cells=Regex.Split(line.Trim(),@"\s+");
                if(cells.Length!=2||!Regex.IsMatch(cells[0],@"^(?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2}$")||
                    cells[0]=="00:00:00:00:00:00"||(Convert.ToByte(cells[0].Substring(0,2),16)&1)!=0)
                    throw new FormatException("В каждой строке нужен MAC одного адаптера и его IPv4, например 52:54:00:00:00:01 10.38.1.20.");
                uint ip=host(cells[1],"Адрес резервирования");
                if(!macs.Add(cells[0])||!occupied.Add(ip))throw new FormatException("MAC и IP в резервированиях должны быть уникальны. Адрес службы уже занят.");
                if(rows.Count>=1024)throw new FormatException("В одной области допустимо до 1024 резервирований.");
                rows.Add(J.O("mac",cells[0].ToLowerInvariant(),"ip",cells[1]));
            }
            data["reservations"]=rows.ToArray();
        }
        if((ulong)occupied.Count(ip=>ip>=start&&ip<=end)==(ulong)end-start+1)
            throw new FormatException("Оставь в пуле хотя бы один адрес для динамической выдачи.");
        return data;
    }

    static uint ParseIp(string input,string label){
        string[] parts=input.Trim().Split('.');
        uint result=0;
        if(parts.Length!=4)throw new FormatException(label+": нужен адрес IPv4.");
        foreach(string part in parts){
            byte number;
            if(!Regex.IsMatch(part,@"^(?:0|[1-9][0-9]{0,2})$")||!Byte.TryParse(part,out number))
                throw new FormatException(label+": нужен адрес IPv4.");
            result=(result<<8)|number;
        }
        return result;
    }
}
