"""Check local targets used by the public guides and device notices without a network."""
from functools import lru_cache
from pathlib import Path
import posixpath
import re
import subprocess
from urllib.parse import unquote, urlsplit


ROOT = Path(__file__).resolve().parents[2]
PRODUCT = "TaskBarWidgets/"
GUIDES = ("README.md", "README.zh-CN.md", PRODUCT + "README.md", PRODUCT + "THIRD-PARTY-NOTICES.md",
          PRODUCT + "docs/外设电量.md", PRODUCT + "docs/界面统一方案.md", PRODUCT + "scripts/data/README.md")
LINK = re.compile(r'(?:\]\(|(?:src|srcset|href)=")([^"\s)]+)')


def markdown(path):
    # Ignore documentation samples inside fenced blocks.
    return re.sub(r"(?ms)^ *\x60{3}.*?^ *\x60{3} *$", "", (ROOT / path).read_text(encoding="utf-8-sig"))


@lru_cache(maxsize=None)
def anchors(path):
    text = markdown(path)
    headings = re.findall(r"(?m)^#{1,6} +(.+)$", text)
    return {re.sub(r"[^\w\- ]", "", heading.lower()).strip().replace(" ", "-") for heading in headings} | set(
        re.findall(r'<a (?:name|id)="([^"]+)"', text))


def check_link(source, url, tracked):
    link = urlsplit(url)
    if link.scheme in {"https", "http", "mailto"}:
        return None
    local = unquote(link.path)
    path = posixpath.normpath(posixpath.join(posixpath.dirname(source), local)) if local else source
    if (link.scheme or link.netloc or "\\" in path or ":" in path or path.startswith(("/", "../")) or
            not (ROOT / path).resolve().is_relative_to(ROOT)):
        raise ValueError("outside the source tree")
    target = ROOT / path
    if not target.exists():
        raise ValueError("missing target")
    if tracked is not None and path not in tracked:
        raise ValueError("not tracked under this exact spelling")
    anchor = unquote(link.fragment)
    if anchor and path.lower().endswith(".md") and anchor not in anchors(path):
        raise ValueError("missing section")
    return path


def main():
    tracked = None
    if (ROOT / ".git").exists():
        names = subprocess.check_output(["git", "ls-files", "-z"], cwd=ROOT).decode("utf-8").split("\0")
        tracked = {path for path in names if path}
        tracked.update(parent.as_posix() for name in names for parent in Path(name).parents)
    errors = []
    count = 0
    for guide in GUIDES:
        for url in LINK.findall(markdown(guide)):
            try:
                if check_link(guide, url, tracked):
                    count += 1
            except ValueError as error:
                errors.append(f"{guide} -> {url}: {error}")
    if errors:
        raise SystemExit("\n".join(errors))
    print(f"Checked {count} local document links, section references and image paths.")


if __name__ == "__main__":
    main()
