"""Export the schema 2 peripheral inventory as a self-contained offline page."""

import argparse
import json
from pathlib import Path
import re
import unicodedata


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "docs/peripheral-compatibility.json"
TEMPLATE = Path(__file__).with_name("peripheral-browser.html")
DEFAULT_OUTPUT = ROOT / "artifacts/peripherals/peripheral-compatibility.html"


# Discovery and battery selection never consult these search synonyms.
# Derive model synonyms from the name alone. Several models can share a protocol.
SEARCH_NAMES = (
    ("logitech", "罗技", "logicool"), ("razer", "雷蛇"), ("rapoo", "雷柏"),
    ("steelseries", "赛睿"), ("hyperx", "极度未知"), ("corsair", "海盗船"),
    ("mchose", "迈从"), ("aula", "狼蛛"), ("ajazz", "黑爵"), ("eweadn", "前行者"),
    ("dareu", "达尔优"), ("lofree", "洛斐"), ("langtu", "狼途"), ("cherry", "樱桃"),
    ("flydigi", "飞智"), ("8bitdo", "八位堂"), ("valkyrie", "瓦尔基里"),
    ("nintendo", "任天堂"), ("sony", "索尼"), ("microsoft", "微软"),
    ("rog", "玩家国度"), ("azoth", "夜魔"), ("moondrop", "水月雨"),
    ("amazon", "亚马逊"), ("xiaomi", "小米"),
)


def searchable(row):
    name = unicodedata.normalize("NFKC", row.get("name", "")).lower()
    tokens = set(re.findall(r"[a-z0-9]+", name))
    terms = [re.sub(r"[\s._/()\-]+", "", name)]
    for group in SEARCH_NAMES:
        if any(word in tokens if word.isascii() else word in name for word in group):
            terms.extend(group)
    if tokens & {"rog", "tuf", "asus"}:
        terms.extend(("asus", "华硕"))
    if "airpods" in tokens:
        terms.extend(("apple", "苹果"))
    if "xbox" in tokens and "elite" in tokens and "series 2" in name:
        terms.extend(("精英二代", "精英2"))
    return {**row, "searchHints": " ".join(dict.fromkeys(terms)).strip()}


def render(inventory):
    if inventory.get("schemaVersion") != 2:
        raise ValueError("Expected peripheral inventory schema 2.")
    data = {
        "devices": [searchable(row) for row in inventory["devices"]],
        "hardwareChecks": [searchable(row) for row in inventory["hardwareChecks"]],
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
