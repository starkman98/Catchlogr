"""Check opaque MAUI colours before device verification of rendered controls."""
from pathlib import Path
import unittest
from xml.etree import ElementTree


def luminance(rgb):
    def linear(channel):
        value = int(channel, 16) / 255
        return value / 12.92 if value <= .04045 else ((value + .055) / 1.055) ** 2.4

    return sum(weight * linear(rgb[i:i + 2])
               for i, weight in zip((1, 3, 5), (.2126, .7152, .0722)))


class PaletteTests(unittest.TestCase):
    def test_text_contrast(self):
        styles = Path(__file__).resolve().parents[2] / "src/Catchlogr.Mobile/Resources/Styles"
        key = "{http://schemas.microsoft.com/winfx/2009/xaml}Key"
        colors = {node.attrib[key]: node.text for node in
                  ElementTree.parse(styles / "Colors.xaml").findall("{*}Color")}
        for theme in ("", "Dark"):
            pairs = [(ink, paper) for ink in ("Ink", "Muted", "Primary", "Danger")
                     for paper in ("Canvas", "Surface")]
            pairs.extend([("Primary", "Tint"), ("OnPrimary", "Primary"), ("Muted", "Disabled")])
            for foreground, background in pairs:
                with self.subTest(theme=theme, foreground=foreground, background=background):
                    low, high = sorted(luminance(colors[name + theme]) for name in (foreground, background))
                    self.assertGreaterEqual((high + .05) / (low + .05), 4.5)
