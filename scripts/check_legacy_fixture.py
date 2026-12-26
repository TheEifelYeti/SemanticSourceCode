"""Keep the isolated net472 sample out of the product dependency policy."""
import hashlib
import json
from pathlib import Path
import xml.etree.ElementTree as ET

fixture = Path(__file__).resolve().parents[1] / "SemanticSourceCode.Tests/Fixtures/LegacyWebApi"
assets = json.loads((fixture / "obj/project.assets.json").read_bytes())
expected = json.loads((fixture / "reviewed-licenses.json").read_bytes())
actual = {}
for key, package in assets["libraries"].items():
    directory = next(Path(root) / package["path"] for root in assets["packageFolders"]
                     if (Path(root) / package["path"]).is_dir())
    metadata = ET.parse(next(directory.glob("*.nuspec"))).find("{*}metadata")
    license_node = metadata.find("{*}license")
    if license_node is None:
        actual[key] = metadata.findtext("{*}licenseUrl")
    elif license_node.get("type") == "expression":
        actual[key] = license_node.text
    elif license_node.text == "NET_Library_EULA_ENU.txt":
        actual[key] = "EULA-SHA256:" + hashlib.sha256((directory / license_node.text).read_bytes()).hexdigest()
    else:
        raise SystemExit(f"Review fixture license for {key}")
if not actual or not all(actual.values()) or actual != expected:
    raise SystemExit("Legacy fixture dependencies changed. Review terms and locked versions.")
print(f"Verified license metadata for {len(actual)} isolated fixture packages.")
