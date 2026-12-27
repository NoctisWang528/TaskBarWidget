"""Export the schema 2 peripheral inventory as a self-contained offline page."""

import argparse
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "docs/peripheral-compatibility.json"
TEMPLATE = Path(__file__).with_name("peripheral-browser.html")
DEFAULT_OUTPUT = ROOT / "artifacts/peripherals/peripheral-compatibility.html"


def render(inventory):
    if inventory.get("schemaVersion") != 2:
        raise ValueError("Expected peripheral inventory schema 2.")
    data = {
        "devices": inventory["devices"],
        "hardwareChecks": inventory["hardwareChecks"],
        "vigilWatt": {"rules": inventory.get("vigilWatt", {}).get("rules", [])},
    }
    # Keep even literal closing script tags inside the inert JSON block.
    payload = json.dumps(data, ensure_ascii=False, separators=(",", ":"))
    payload = payload.replace("&", "\\u0026").replace("<", "\\u003c").replace(">", "\\u003e")
    template = TEMPLATE.read_text(encoding="utf-8")
    if template.count("__INVENTORY_JSON__") != 1:
        raise ValueError("Expected a single inventory block in the lookup page.")
    return template.replace("__INVENTORY_JSON__", payload, 1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT)
    parser.add_argument("--check", action="store_true", help="Check a built lookup page without rewriting it.")
    args = parser.parse_args()
    output = args.output
    if output.suffix.lower() not in (".html", ".htm") or output.resolve() == TEMPLATE.resolve():
        parser.error("Choose an HTML output file separate from the template.")

    page = render(json.loads(SOURCE.read_text(encoding="utf-8-sig"))).encode("utf-8")
    if args.check:
        if not output.is_file() or output.read_bytes() != page:
            parser.error("Missing or stale offline peripheral lookup. Rebuild the UI.")
        return
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_bytes(page)


if __name__ == "__main__":
    main()
