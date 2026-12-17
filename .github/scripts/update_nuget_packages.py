"""Resolve central NuGet dependencies to the latest stable versions before CI builds."""
import concurrent.futures
import json
from pathlib import Path
import re
import urllib.request
import xml.etree.ElementTree as ET


# Roslyn analyzer/generator packages define the minimum supported compiler version (matching
# global.json's .NET SDK), so bumping them to a newer Roslyn release breaks older SDKs with CS9057.
PINNED_PACKAGES = {"Microsoft.CodeAnalysis.CSharp"}


def latest_stable(package):
    url = f"https://api.nuget.org/v3-flatcontainer/{package.lower()}/index.json"
    with urllib.request.urlopen(url, timeout=60) as response:
        versions = json.load(response)["versions"]
    stable = [v for v in versions if "-" not in v]
    if not stable:
        raise RuntimeError(f"No stable version for {package}")
    return package, max(stable, key=lambda v: tuple(int(n) for n in v.split(".")))


def main():
    path = Path(__file__).resolve().parents[2] / "Directory.Packages.props"
    source = path.read_text()
    current = {node.attrib["Include"]: node.attrib["Version"] for node in ET.fromstring(source).iter("PackageVersion")}
    for package in PINNED_PACKAGES:
        if package in current:
            print(f"{package}: {current[package]} (pinned compiler floor, kept)", flush=True)
    packages = [package for package in current if package not in PINNED_PACKAGES]
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        resolved = dict(pool.map(latest_stable, packages))
    for package, version in resolved.items():
        print(f"{package}: {version}", flush=True)
        source = re.sub(r'(<PackageVersion Include="' + re.escape(package) + r'" Version=")[^"]+("\s*/>)',
                        lambda m: m[1] + version + m[2], source)
    path.write_text(source)


if __name__ == "__main__":
    main()
