"""Measure the actual QemuM palettes. No Windows UI or third-party modules needed."""
import re
from pathlib import Path

def luminance(rgb):
    def linear(channel):
        c = int(channel, 16) / 255
        return c / 12.92 if c <= .04045 else ((c + .055) / 1.055) ** 2.4
    r, g, b = [linear(rgb[i:i+2]) for i in (0, 2, 4)]
    return .2126 * r + .7152 * g + .0722 * b

def ratio(a, b):
    low, high = sorted([luminance(a), luminance(b)])
    return (high + .05) / (low + .05)

def main():
    source = (Path(__file__).resolve().parents[2] / "src/gui/ThemePalette.cs").read_text(encoding="utf-8-sig")
    roles = re.findall(r'new Role\("(\w+)","#([\dA-F]{6})","#([\dA-F]{6})"', source)
    assert len(roles) >= 24
    print("| Роль | Светлая | Тёмная |\n|---|---|---|")
    for name, light, dark in roles:
        print(f"| {name} | #{light} | #{dark} |")
    for index, name in enumerate(("Светлая", "Тёмная")):
        colors = {role: (l,d)[index] for role,l,d in roles}
        assert len(set(colors.values())) == len(roles)
        print(f"\n## {name}\n\n| Передний план | Минимальная контрастность | Фон | Цель |\n|---|---:|---|---:|")
        checks = [
            ("Text Muted", "Bg Panel Card Field Surface ButtonFill Hover Selected", 4.5),
            ("Green Red Yellow Link", "Bg Panel Card Field Surface Selected", 4.5),
            ("Disabled", "Bg Panel Card Field ButtonFill", 4.5),
            ("OnSelected", "Selected", 4.5),
            ("OnAccent", "Accent AccentHover AccentPressed", 4.5),
            ("Focus Border", "Bg Panel Field Surface", 3),
            ("Accent", "Bg Panel", 3)
        ]
        for fronts, backs, target in checks:
            for fg in fronts.split():
                value, bg = min((ratio(colors[fg], colors[b]), b) for b in backs.split())
                print(f"| {fg} | {value:.2f} | {bg} | {target} |")
                assert value >= target, (name, fg, bg, value)

if __name__ == "__main__":
    main()
