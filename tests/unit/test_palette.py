"""Check semantic palette pairs and direct WinForms color overrides."""
from pathlib import Path
import re
import unittest

GUI = Path(__file__).resolve().parents[2] / 'src/gui'


def luminance(rgb):
    def linear(channel):
        v = channel / 255
        return v / 12.92 if v <= .04045 else ((v + .055) / 1.055) ** 2.4
    return sum(weight * linear(value) for weight, value in
               zip((.2126, .7152, .0722), bytes.fromhex(rgb)))


class PaletteTests(unittest.TestCase):
    def test_pairs(self):
        palette = (GUI / 'ThemePalette.cs').read_text(encoding='utf-8')
        roles = re.findall(r'new Role\("(\w+)","#(\w{6})","#(\w{6})"', palette)
        surfaces = 'Bg Panel Card Surface Field ButtonFill Selected Hover Pressed'
        for i, mode in enumerate(('Light', 'Dark'), 1):
            values = {row[0]: luminance(row[i]) + .05 for row in roles}
            for limit, inks, fills in [
                (4.5, 'Text Muted Disabled Green Red Yellow Link', surfaces),
                (4.5, 'OnAccent', 'Accent AccentHover AccentPressed'),
                (4.5, 'OnSelected', 'Selected'),
                (3, 'Border Focus', surfaces),
            ]:
                worst = min((max(values[a], values[b]) / min(values[a], values[b]), a, b)
                            for a in inks.split() for b in fills.split())
                with self.subTest(theme=mode, roles=inks):
                    if __name__ == '__main__':
                        print(mode, worst)
                    self.assertGreaterEqual(worst[0], limit, worst)

    def test_gui_sources(self):
        for file in GUI.glob('*.cs'):
            if file.name == 'ThemePalette.cs':
                continue
            for number, line in enumerate(file.read_text(encoding='utf-8').splitlines(), 1):
                if re.search(r'SystemColors\.|Color\.(White|Black)\b|Color\.FromArgb\(\s*\d+,\s*\d+,', line):
                    self.fail(f'{file.name}:{number} literal color')
                if 'new CheckBox' in line:
                    self.assertIn('ForeColor', line, f'{file.name}:{number}')


if __name__ == '__main__':
    unittest.main()
