using System;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

enum ThemeMode { Light, Dark, System }

// Only palette resolution and read-only preference access are shared with
// the separate update UI. No dependency on manager windows or VM services.
static partial class Theme {
    public static bool IsDark {get; private set;}
    public static bool HighContrast {get; private set;}
    // Every value used by painting code resolves against the current palette.
    // Keep distinct RGBs for roles that diverge on the next theme change.
    internal sealed class Role {
        internal readonly string Name;
        internal readonly Color Light, Dark;
        readonly Func<Color> system;
        internal Role(string name,string light,string dark,Func<Color> contrast) {
            Name=name; Light=ColorTranslator.FromHtml(light); Dark=ColorTranslator.FromHtml(dark);
            system=contrast; Roles.Add(this);
        }
        internal Color Value { get { return HighContrast ? system() : IsDark ? Dark : Light; } }
    }
    internal static readonly List<Role> Roles=new List<Role>();
    static readonly Role BgRole=new Role("Bg","#F4F1EA","#151515",()=>SystemColors.Window);
    public static Color Bg {get{return BgRole.Value;}}
    static readonly Role PanelRole=new Role("Panel","#ECE8DF","#1A1A1A",()=>SystemColors.Control);
    public static Color Panel {get{return PanelRole.Value;}}
    static readonly Role CardRole=new Role("Card","#E4DFD6","#222222",()=>SystemColors.ControlLight);
    public static Color Card {get{return CardRole.Value;}}
    static readonly Role SurfaceRole=new Role("Surface","#F1ECE3","#202020",()=>SystemColors.Control);
    public static Color Surface {get{return SurfaceRole.Value;}}
    static readonly Role FieldRole=new Role("Field","#FCF9F3","#282828",()=>SystemColors.Window);
    public static Color Field {get{return FieldRole.Value;}}
    static readonly Role TextRole=new Role("Text","#141210","#F3F3F3",()=>SystemColors.WindowText);
    public static Color Text {get{return TextRole.Value;}}
    static readonly Role MutedRole=new Role("Muted","#524C44","#B6B6B6",()=>SystemColors.WindowText);
    public static Color Muted {get{return MutedRole.Value;}}
    static readonly Role DashboardDetailRole=new Role("DashboardDetail","#38332D","#B7B7B7",()=>SystemColors.WindowText);
    public static Color DashboardDetail {get{return DashboardDetailRole.Value;}}
    static readonly Role DisabledRole=new Role("Disabled","#544D43","#A6A6A6",()=>SystemColors.GrayText);
    public static Color Disabled {get{return DisabledRole.Value;}}
    static readonly Role AccentRole=new Role("Accent","#FA3900","#FF5722",()=>SystemColors.Highlight);
    public static Color Accent {get{return AccentRole.Value;}}
    static readonly Role OnAccentRole=new Role("OnAccent","#120D08","#130E0C",()=>SystemColors.HighlightText);
    public static Color OnAccent {get{return OnAccentRole.Value;}}
    static readonly Role AccentHoverRole=new Role("AccentHover","#FF5621","#FF713E",()=>SystemColors.Highlight);
    public static Color AccentHover {get{return AccentHoverRole.Value;}}
    static readonly Role AccentPressedRole=new Role("AccentPressed","#F33D06","#F64B18",()=>SystemColors.Highlight);
    public static Color AccentPressed {get{return AccentPressedRole.Value;}}
    static readonly Role LinkRole=new Role("Link","#932504","#FF8D64",()=>SystemColors.HotTrack);
    public static Color Link {get{return LinkRole.Value;}}
    static readonly Role LineRole=new Role("Line","#C6C0B4","#393939",()=>SystemColors.WindowFrame);
    public static Color Line {get{return LineRole.Value;}}
    static readonly Role BorderRole=new Role("Border","#72685E","#909090",()=>SystemColors.WindowText);
    public static Color Border {get{return BorderRole.Value;}}
    static readonly Role FocusRole=new Role("Focus","#9C3005","#FF7447",()=>SystemColors.WindowText);
    public static Color Focus {get{return FocusRole.Value;}}
    static readonly Role SelectedRole=new Role("Selected","#E7DAC8","#403029",()=>SystemColors.Highlight);
    public static Color Selected {get{return SelectedRole.Value;}}
    static readonly Role OnSelectedRole=new Role("OnSelected","#221C15","#FFF4ED",()=>SystemColors.HighlightText);
    public static Color OnSelected {get{return OnSelectedRole.Value;}}
    static readonly Role HoverRole=new Role("Hover","#E1D9CE","#323232",()=>SystemColors.ControlLight);
    public static Color Hover {get{return HoverRole.Value;}}
    static readonly Role PressedRole=new Role("Pressed","#D8CEBF","#3C3C3C",()=>SystemColors.ControlDark);
    public static Color Pressed {get{return PressedRole.Value;}}
    static readonly Role ButtonFillRole=new Role("ButtonFill","#E9E2D7","#2D2D2D",()=>SystemColors.ButtonFace);
    public static Color ButtonFill {get{return ButtonFillRole.Value;}}
    static readonly Role GreenRole=new Role("Green","#405224","#9BCA90",()=>SystemColors.WindowText);
    public static Color Green {get{return GreenRole.Value;}}
    static readonly Role RedRole=new Role("Red","#90290E","#FF8B7B",()=>SystemColors.WindowText);
    public static Color Red {get{return RedRole.Value;}}
    static readonly Role YellowRole=new Role("Yellow","#724000","#EBC370",()=>SystemColors.WindowText);
    public static Color Yellow {get{return YellowRole.Value;}}
    // Arbitrary library colours are outside the theme. Pick the more legible ink.
    internal static Color IconInk(Color fill){
        Func<double,double> linear=c=>c<=.04045?c/12.92:Math.Pow((c+.055)/1.055,2.4);
        double y=.2126*linear(fill.R/255d)+.7152*linear(fill.G/255d)+.0722*linear(fill.B/255d);
        return y>.179?Color.Black:Color.White;
    }
    public static Color Overlay {get{return HighContrast?Color.Transparent:IsDark?Color.FromArgb(112,0,0,0):Color.FromArgb(0x49,0x1c,0x18,0x13);}}

    static ThemeMode ReadMode(string preferencePath) {
        ThemeMode initial=ThemeMode.System;
        try {
            var file=new FileInfo(preferencePath);
            if(file.Exists && file.Length<=64 && (file.Attributes&FileAttributes.ReparsePoint)==0){
                string value=System.IO.File.ReadAllText(file.FullName).Trim();
                if(value=="Light")initial=ThemeMode.Light;
                else if(value=="Dark")initial=ThemeMode.Dark;
            }
        } catch(IOException){} catch(UnauthorizedAccessException){} catch(System.Security.SecurityException){}
        return initial;
    }

    static bool WindowsDark() {
        try {
            object setting=Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize","AppsUseLightTheme",null);
            return setting is int && (int)setting==0;
        } catch(IOException){} catch(UnauthorizedAccessException){} catch(System.Security.SecurityException){}
        return false;
    }

    static bool ResolveDark(ThemeMode mode,bool contrast) {
        return contrast ? SystemColors.Window.GetBrightness()<.5F :
            mode==ThemeMode.Dark || (mode==ThemeMode.System && WindowsDark());
    }

#if QEMUM_UPDATER
    public static void LoadPalette(string dataRoot) {
        HighContrast=SystemInformation.HighContrast;
        IsDark=ResolveDark(ReadMode(Path.Combine(dataRoot,"qemum-theme.txt")),HighContrast);
    }
#endif
}
