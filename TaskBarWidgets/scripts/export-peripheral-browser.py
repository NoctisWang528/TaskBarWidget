"""Export the schema 2 peripheral inventory as a self-contained offline page."""

import argparse
import json
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "docs/peripheral-compatibility.json"
TEMPLATE = Path(__file__).with_name("peripheral-browser.html")
DEFAULT_OUTPUT = ROOT / "artifacts/peripherals/peripheral-compatibility.html"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT)
    output = parser.parse_args().output
    if output.suffix.lower() not in (".html", ".htm") or output.resolve() == TEMPLATE.resolve():
        parser.error("Choose an HTML output file separate from the template.")

    inventory = json.loads(SOURCE.read_text(encoding="utf-8-sig"))
    if inventory["schemaVersion"] != 2:
        parser.error("Expected peripheral inventory schema 2.")
    data = {
        "devices": inventory["devices"],
        "hardwareChecks": inventory["hardwareChecks"],
        "vigilWatt": {"rules": inventory.get("vigilWatt", {}).get("rules", [])},
    }
    # Keep even literal closing script tags inside the inert JSON block.
    payload = json.dumps(data, ensure_ascii=False, separators=(",", ":"))
    payload = payload.replace("&", "\\u0026").replace("<", "\\u003c").replace(">", "\\u003e")
    template = TEMPLATE.read_text(encoding="utf-8")
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("w", encoding="utf-8", newline="\n") as page:
        page.write(template.replace("__INVENTORY_JSON__", payload, 1))


if __name__ == "__main__":
    main()
