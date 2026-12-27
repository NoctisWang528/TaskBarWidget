"""Keep native and managed peripheral symbols in sync without runtime file I/O."""
import argparse
from pathlib import Path
import re


def glyph_header(root):
    """Generate the native lookup from the same symbol catalog as WinUI."""
    source = (root / 'Contracts/PeripheralKinds.cs').read_text(encoding='utf-8-sig')
    entries = re.findall(r'^\s+"([a-z]+)" => \("\\u([A-F0-9]{4})", "[^"]+"\),$', source, re.M)
    fallback = re.search(r'_ => \("\\u([A-F0-9]{4})",', source)
    if not fallback or len(entries) != source.count('=> ("') - 1 or len(dict(entries)) != len(entries):
        raise ValueError("Cannot extract all peripheral glyphs. Check Contracts/PeripheralKinds.cs.")
    return ('// Generated from Contracts/PeripheralKinds.cs by generate-peripheral-glyphs.py.\n'
            '#pragma once\n#include <cstdint>\n#include <string_view>\n\n'
            'namespace PeripheralTaskbar\n{\n'
            '    constexpr std::uint32_t GlyphFor(std::wstring_view kind)\n    {\n'
            + ''.join(f'        if (kind == L"{kind}") return 0x{glyph};\n' for kind, glyph in entries)
            + f'        return 0x{fallback[1]};\n    }}\n}}\n')


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true")
    options = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    target = root / "Native/Builtins/Peripherals/PeripheralGlyphs.h"
    expected = glyph_header(root)
    if options.check:
        if not target.is_file() or target.read_text(encoding="utf-8") != expected:
            raise SystemExit("Stale native symbols. Run python scripts/generate-peripheral-glyphs.py")
        print("WinUI and native peripheral symbols match.")
    else:
        target.write_text(expected, encoding="utf-8", newline="\n")
