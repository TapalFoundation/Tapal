#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
theme="$root/src/Tapal.UI/Styles/TapalTheme.axaml"
main_window="$root/src/Tapal.UI/Views/MainWindow.axaml"

python3 - "$theme" "$main_window" <<'PY'
import math
import pathlib
import re
import sys
import xml.etree.ElementTree as ET

theme_path = pathlib.Path(sys.argv[1])
main_window_path = pathlib.Path(sys.argv[2])
x_key = "{http://schemas.microsoft.com/winfx/2006/xaml}Key"
hex_pattern = re.compile(r"#[0-9A-Fa-f]{6}(?:[0-9A-Fa-f]{2})?")
resource_pattern = re.compile(r"\{StaticResource\s+(Tapal(?:Brush|Space|Radius|Control|Row|Type|Line)[A-Za-z0-9]+)\}")

errors = []
theme_tree = ET.parse(theme_path)
theme_root = theme_tree.getroot()
resources_element = next(
    (element for element in theme_root if element.tag.rsplit("}", 1)[-1] == "Styles.Resources"),
    None,
)
if resources_element is None:
    raise SystemExit("Theme contract failed: Styles.Resources is missing")

all_keys = []
brushes = {}
for element in resources_element:
    key = element.attrib.get(x_key)
    if not key:
        continue
    all_keys.append(key)
    if element.tag.rsplit("}", 1)[-1] == "SolidColorBrush":
        color = element.attrib.get("Color", "").upper()
        if not hex_pattern.fullmatch(color):
            errors.append(f"{key} does not use an explicit hex color")
        brushes[key] = color

duplicates = sorted({key for key in all_keys if all_keys.count(key) > 1})
if duplicates:
    errors.append(f"duplicate resource keys: {', '.join(duplicates)}")

expected = {
    "TapalBrushSurfaceCanvas": "#F2F4F7",
    "TapalBrushSurfaceRaised": "#FFFFFF",
    "TapalBrushSurfaceSubtle": "#F7F8FA",
    "TapalBrushTextPrimary": "#1A1D21",
    "TapalBrushTextSecondary": "#505862",
    "TapalBrushTextMuted": "#68727E",
    "TapalBrushBorderSubtle": "#E5E8EC",
    "TapalBrushStateSuccess": "#1E6B45",
    "TapalBrushStateWarning": "#8A4B08",
    "TapalBrushStateDanger": "#B42318",
    "TapalBrushStateInfo": "#175CD3",
    "TapalBrushDarkCanvas": "#0B0D10",
    "TapalBrushDarkSurface": "#111419",
    "TapalBrushDarkRaised": "#171B21",
    "TapalBrushDarkSubtle": "#1E232A",
    "TapalBrushDarkSelected": "#252B33",
    "TapalBrushDarkPressed": "#313842",
    "TapalBrushDarkBorder": "#2C333C",
    "TapalBrushDarkBorderStrong": "#3A424D",
    "TapalBrushDarkText": "#F5F7FA",
    "TapalBrushDarkMuted": "#BBC2CC",
    "TapalBrushDarkTextMuted": "#858E9A",
    "TapalBrushHighContrastSurface": "#FFFFFF",
    "TapalBrushHighContrastText": "#050505",
}
for key, color in expected.items():
    if brushes.get(key) != color:
        errors.append(f"{key} must be {color}, found {brushes.get(key, 'missing')}")

required_semantic = {
    "TapalBrushStatePrivacy",
    "TapalBrushStateProviderLimited",
    "TapalBrushStateOffline",
    "TapalBrushStateProtected",
    "TapalBrushStateAiLocal",
    "TapalBrushStateAiCloud",
    "TapalBrushDarkStateSuccess",
    "TapalBrushDarkStateWarning",
    "TapalBrushDarkStateDanger",
    "TapalBrushDarkStateInfo",
}
missing_semantic = sorted(required_semantic - set(brushes))
if missing_semantic:
    errors.append(f"missing semantic tokens: {', '.join(missing_semantic)}")

obsolete_dark = {"#160D0A", "#21110D", "#2C1711", "#3A1D16", "#4A251C", "#5A2E23"}
for key, color in brushes.items():
    if key.startswith("TapalBrushDark") and color in obsolete_dark:
        errors.append(f"{key} uses obsolete brown dark value {color}")

def rgb(color):
    value = color.lstrip("#")
    if len(value) == 8:
        value = value[2:]
    return tuple(int(value[index:index + 2], 16) / 255 for index in (0, 2, 4))

def luminance(color):
    channels = []
    for channel in rgb(color):
        channels.append(channel / 12.92 if channel <= 0.04045 else ((channel + 0.055) / 1.055) ** 2.4)
    return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2]

def contrast(foreground, background):
    first = luminance(foreground)
    second = luminance(background)
    return (max(first, second) + 0.05) / (min(first, second) + 0.05)

contrast_pairs = [
    ("Light primary text", "TapalBrushTextPrimary", "TapalBrushSurfaceRaised", 4.5),
    ("Light secondary text", "TapalBrushTextSecondary", "TapalBrushSurfaceRaised", 4.5),
    ("Light muted text", "TapalBrushTextMuted", "TapalBrushSurfaceRaised", 4.5),
    ("Light primary action", "TapalBrushAccent", "TapalBrushSurfaceRaised", 4.5),
    ("Light success", "TapalBrushStateSuccess", "TapalBrushSurfaceRaised", 4.5),
    ("Light warning", "TapalBrushStateWarning", "TapalBrushSurfaceRaised", 4.5),
    ("Light danger", "TapalBrushStateDanger", "TapalBrushSurfaceRaised", 4.5),
    ("Light information", "TapalBrushStateInfo", "TapalBrushSurfaceRaised", 4.5),
    ("Inverse primary action", "TapalBrushTextInverse", "TapalBrushAccent", 4.5),
    ("Dark primary text", "TapalBrushDarkText", "TapalBrushDarkCanvas", 4.5),
    ("Dark secondary text", "TapalBrushDarkMuted", "TapalBrushDarkSurface", 4.5),
    ("Dark muted text", "TapalBrushDarkTextMuted", "TapalBrushDarkSurface", 4.5),
    ("Dark focus", "TapalBrushDarkFocus", "TapalBrushDarkCanvas", 3.0),
    ("Dark success", "TapalBrushDarkStateSuccess", "TapalBrushDarkRaised", 4.5),
    ("Dark warning", "TapalBrushDarkStateWarning", "TapalBrushDarkRaised", 4.5),
    ("Dark danger", "TapalBrushDarkStateDanger", "TapalBrushDarkRaised", 4.5),
    ("Dark information", "TapalBrushDarkStateInfo", "TapalBrushDarkRaised", 4.5),
    ("High Contrast primary", "TapalBrushHighContrastText", "TapalBrushHighContrastSurface", 7.0),
    ("High Contrast muted", "TapalBrushHighContrastMuted", "TapalBrushHighContrastSurface", 7.0),
    ("High Contrast focus", "TapalBrushHighContrastFocus", "TapalBrushHighContrastSurface", 4.5),
    ("Liquid Light primary text", "TapalBrushLiquidLightText", "TapalBrushLiquidLightSurface", 4.5),
    ("Liquid Light secondary text", "TapalBrushLiquidLightSecondary", "TapalBrushLiquidLightSurface", 4.5),
    ("Liquid Light muted text", "TapalBrushLiquidLightMuted", "TapalBrushLiquidLightSurface", 4.5),
    ("Liquid Light Rust CTA text", "TapalBrushLiquidOnAccent", "TapalBrushLiquidRust", 4.5),
    ("Liquid Dark primary text", "TapalBrushLiquidDarkText", "TapalBrushLiquidDarkCanvas", 4.5),
    ("Liquid Dark secondary text", "TapalBrushLiquidDarkSecondary", "TapalBrushLiquidDarkSurface", 4.5),
    ("Liquid Dark muted text", "TapalBrushLiquidDarkMuted", "TapalBrushLiquidDarkSurface", 4.5),
    ("Liquid Dark Coral on obsidian", "TapalBrushLiquidCoral", "TapalBrushLiquidDarkCanvas", 4.5),
]

forbidden_legacy = ("193528", "E7F0DB")
for target_name, target_text in (("TapalTheme.axaml", theme_path.read_text(encoding="utf-8")), ("MainWindow.axaml", main_window_path.read_text(encoding="utf-8"))):
    upper_text = target_text.upper()
    for bad in forbidden_legacy:
        if bad in upper_text:
            errors.append(f"{target_name} contains forbidden legacy green hex #{bad}")

results = []
for label, foreground_key, background_key, minimum in contrast_pairs:
    if foreground_key not in brushes or background_key not in brushes:
        errors.append(f"contrast pair {label} references a missing brush")
        continue
    ratio = contrast(brushes[foreground_key], brushes[background_key])
    results.append((label, ratio, minimum))
    if ratio + 1e-9 < minimum:
        errors.append(f"{label} contrast {ratio:.2f}:1 is below {minimum:.1f}:1")

main_window_text = main_window_path.read_text(encoding="utf-8")
if hex_pattern.search(main_window_text):
    errors.append("MainWindow.axaml contains a raw hex color; use a theme resource")
if "LinearGradientBrush" in main_window_text or "RadialGradientBrush" in main_window_text:
    errors.append("MainWindow.axaml contains a decorative gradient")

approved_shadow_colors = {
    "#00000000",
    "#0D000000",
    "#10000000",
    "#12000000",
    "#14000000",
    "#1A000000",
    "#20000000",
    "#24000000",
    "#26000000",
    "#3D000000",
}
for element in theme_root.iter():
    if element is resources_element or element in list(resources_element):
        continue
    for name, value in element.attrib.items():
        colors = [match.upper() for match in hex_pattern.findall(value)]
        if not colors:
            continue
        if element.tag.rsplit("}", 1)[-1] == "Setter" and element.attrib.get("Property") == "BoxShadow":
            unknown = sorted(set(colors) - approved_shadow_colors)
            if unknown:
                errors.append(f"BoxShadow contains unapproved color(s): {', '.join(unknown)}")
        else:
            errors.append(f"raw color outside resources on {element.tag.rsplit('}', 1)[-1]}.{name}: {value}")

resource_keys = set(all_keys)
for path in (theme_path, main_window_path):
    text = path.read_text(encoding="utf-8")
    for key in resource_pattern.findall(text):
        if key not in resource_keys:
            errors.append(f"{path.name} references missing design token {key}")

if errors:
    for error in errors:
        print(f"Theme contract error: {error}", file=sys.stderr)
    raise SystemExit(1)

print(f"Theme contract passed ({len(brushes)} brush tokens, {len(results)} contrast pairs).")
for label, ratio, minimum in results:
    print(f"  {label}: {ratio:.2f}:1 (minimum {minimum:.1f}:1)")
PY
