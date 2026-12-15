"""Checks that a publish folder is BikPods and shares no identity with an installed WPods.

Usage: python tools/check-brand.py .build/publish
"""
import json
import pathlib
import sys

ASSEMBLIES = ("BikPods.dll", "BikPods.Service.dll")
REQUIRED = ("BikPods.exe", "BikPods.Service.exe", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt", "web/index.html", "wpods_native.dll")
# String literals that would collide with an installed WPods.
SHARED = ("SOFTWARE\\WPods", "Local\\WPods", "WPods.Aap", "WPods.Mic", "WPods.Service", "WPodsService", "WPods.exe", "wpods.log")
PRESENT = {
    "BikPods.dll": ("SOFTWARE\\BikPods\\Service", "BikPods.Aap", "BikPods.Mic", "BikPodsService"),
    "BikPods.Service.dll": ("SOFTWARE\\BikPods\\Service", "BikPods.Aap", "BikPods.Mic", "BikPodsService"),
}


def main(folder: pathlib.Path) -> int:
    problems = [f"missing {name}" for name in REQUIRED if not (folder / name).is_file()]
    problems += [f"left over: {p.name}" for p in folder.iterdir() if p.name.startswith("WPods")]
    for name in ASSEMBLIES:
        path = folder / name
        if not path.is_file():
            problems.append(f"missing {name}")
            continue
        data = path.read_bytes()
        problems += [f"{name} still contains {s!r}" for s in SHARED if s.encode("utf-16-le") in data]
        problems += [f"{name} lacks {s!r}" for s in PRESENT[name] if s.encode("utf-16-le") not in data]
    for page in ("index", "popup", "osd"):
        path = folder / "web" / f"{page}.html"
        if path.is_file() and "<title>BikPods</title>" not in path.read_text("utf-8"):
            problems.append(f"{path.name} has the wrong title")
    locales = list((folder / "locales").glob("*.json"))
    for path in locales:
        labels = json.loads(path.read_text("utf-8-sig"))["labels"]
        # Brand.Localize swaps the exact text "WPods"; any other spelling would stay visible.
        problems += [f"{path.name}: {key} spells the name differently" for key, text in labels.items()
                     if "wpods" in text.replace("WPods", "").lower()]
    print("\n".join(problems) or f"OK: {len(ASSEMBLIES)} assemblies, {len(locales)} locales")
    return 1 if problems or not locales else 0


if __name__ == "__main__":
    sys.exit(main(pathlib.Path(sys.argv[1])))
