"""Audit restored NuGet graphs and prepare notices for a clean publish directory."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import sys
import uuid
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
APP = "SemanticSourceCode"
TESTS = ROOT / (APP + ".Tests")
# Must equal the hash in THIRD-PARTY-NOTICES.txt and the value the workflow
# verifies with sha256sum before this script runs.
NATIVE_HASH = "0b84cbd06418ca3040827deddd650539be05be0f657952426b926c8606217437"
XUNIT_URL = "https://raw.githubusercontent.com/xunit/xunit/master/license.txt"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def license_id(key, meta, test_only):
    item = meta.find("{*}license")
    if item is None:
        # Legacy package has no SPDX field. See the review note in README.
        if (test_only and key == "xunit.abstractions/2.0.3"
                and meta.findtext("{*}licenseUrl") == XUNIT_URL):
            return "Apache-2.0"
        raise ValueError(f"{key}: missing license expression")
    allowed = {"MIT", "Apache-2.0"}
    if test_only:
        allowed.add("BSD-3-Clause")
    require(item.get("type") == "expression" and item.text in allowed,
            f"{key}: manual review required for {item.text!r}")
    return item.text


def assets(project):
    data = json.loads((project / "obj/project.assets.json").read_bytes())
    packages = {key: value for key, value in data["libraries"].items() if value["type"] == "package"}
    require(packages, f"{project}: empty restore")
    direct = {name.lower() for framework in data["project"]["frameworks"].values()
              for name in framework.get("dependencies", {})}
    require(direct <= {k.split("/")[0].lower() for k in packages}, "Incomplete restore")
    return packages, direct, [Path(p) for p in data["packageFolders"]]


def package(key, folders, test_only, notices):
    name, version = key.split("/")
    require(re.fullmatch(r"[a-zA-Z0-9._+-]+", name + version) and name and version, "Invalid package ID")
    relative = Path(name.lower()) / version.lower() / f"{name}.{version}.nupkg".lower()
    archive = next((p / relative for p in folders if (p / relative).is_file()), None)
    require(archive, f"{key}: missing package archive")
    with zipfile.ZipFile(archive) as z:
        specs = [n for n in z.namelist() if "/" not in n and n.lower().endswith(".nuspec")]
        require(len(specs) == 1, f"{key}: ambiguous nuspec")
        meta = ET.fromstring(z.read(specs[0])).find("{*}metadata")
        require(meta is not None and meta.findtext("{*}id", "").lower() == name.lower()
                and meta.findtext("{*}version") == version, f"{key}: metadata mismatch")
        license_name = license_id(key, meta, test_only)
        copyright_text = meta.findtext("{*}copyright", "").strip()
        if not test_only:
            dest = notices / f"{name}@{version}"
            dest.mkdir(exist_ok=True)
            has_license = False
            for index, entry in enumerate(sorted(z.namelist())):
                leaf = entry.rsplit("/", 1)[-1]
                if not re.search("licen[cs]e|notice|copying|copyright", leaf, re.I):
                    continue
                require(re.fullmatch(r"[\w. ()+-]+", leaf), f"{key}: review notice filename")
                content = z.read(entry)
                require(content.strip(), f"{key}: empty notice")
                (dest / f"{index}-{leaf}").write_bytes(content)
                has_license |= leaf.lower().split(".")[0] in {"license", "licence", "copying"}
            if not has_license:
                require(copyright_text, f"{key}: missing attribution")
                if license_name == "MIT":
                    terms = (ROOT / "LICENSE").read_text(encoding="utf-8").split("Permission is hereby granted", 1)
                    require(len(terms) == 2, "MIT template missing")
                    text = "MIT License\n\n" + copyright_text + "\n\nPermission is hereby granted" + terms[1]
                else:
                    text = copyright_text + "\n" + (ROOT / "licenses/Apache-2.0.txt").read_text(encoding="utf-8")
                (dest / "LICENSE.txt").write_text(text, encoding="utf-8")
    return dict(name=name, version=version, license=license_name, copyright=copyright_text,
                sha256=hashlib.sha256(archive.read_bytes()).hexdigest())


def check_native(publish):
    for name in ("LICENSE", "THIRD-PARTY-NOTICES.txt", "vec0.so"):
        require((publish / name).read_bytes() == (ROOT / name).read_bytes(), f"Published {name} differs")
    text = (publish / "THIRD-PARTY-NOTICES.txt").read_text(encoding="utf-8")
    require(hashlib.sha256((publish / "vec0.so").read_bytes()).hexdigest() == NATIVE_HASH
            and all(s in text for s in (NATIVE_HASH, "sqlite-vec v0.1.9", "Copyright (c) 2024 Alex Garcia",
                                        "Permission is hereby granted", "THE SOFTWARE IS PROVIDED")),
            "Review sqlite-vec version, checksum and license")


def component(item, ref):
    return {"type": "library", "name": item["name"], "version": item["version"], "bom-ref": ref,
            "hashes": [{"alg": "SHA-256", "content": item["sha256"]}],
            "licenses": [{"license": {"id": item["license"]}}]}


def prepare_notices(publish):
    """A fresh directory keeps stale notices from a previous run out of the review."""
    notices = publish / "nuget-notices"
    if notices.exists():
        raise ValueError("Use a fresh publish directory; nuget-notices already exists.")
    notices.mkdir()
    return notices


def bom_document(components):
    return {"bomFormat": "CycloneDX", "specVersion": "1.6",
            "serialNumber": f"urn:uuid:{uuid.uuid4()}", "version": 1,
            "metadata": {"timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
                         "component": {"type": "application", "name": APP,
                                       "licenses": [{"license": {"id": "MIT"}}]}},
            "components": components}


def audit(publish):
    check_native(publish)
    app, direct, roots = assets(ROOT)
    tests, test_direct, test_roots = assets(TESTS)
    deps = json.loads((publish / (APP + ".deps.json")).read_bytes())
    published = {key for key, value in deps["libraries"].items() if value["type"] == "package"}
    require(published and published <= app.keys(), "Published package graph differs from restore")
    notices = prepare_notices(publish)
    records, components = [], []
    for key in sorted(app.keys() | tests.keys()):
        test_only = key not in app
        item = package(key, test_roots if test_only else roots,
                       test_only, notices)
        lower = item["name"].lower()
        records.append(dict(item, project="test-only" if test_only else "application",
                            direct=lower in (test_direct if test_only else direct)))
        if not test_only:
            ref = f"pkg:nuget/{item['name']}@{item['version']}"
            components.append(dict(component(item, ref), purl=ref))
    components.append(component(dict(name="sqlite-vec", version="0.1.9", license="MIT",
                                     sha256=NATIVE_HASH), "sqlite-vec-linux-arm64"))
    bom = bom_document(components)
    for name, data in [("sbom.cdx.json", bom), ("nuget-inventory.json", records)]:
        (publish / name).write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    print(f"Reviewed metadata for {len(app)} app packages, {len(records)-len(app)} test-only packages and vec0.so")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish", type=Path)
    try:
        audit(parser.parse_args().publish)
    except (ValueError, OSError, ET.ParseError, zipfile.BadZipFile) as error:
        sys.exit(f"License check failed: {error}")
