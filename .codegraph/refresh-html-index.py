"""Rebuild CodeGraph's JavaScript inputs from the standalone HTML, then sync."""

from html.parser import HTMLParser
from pathlib import Path
import os
import re
import shutil
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / "TranSnow Ember - 学习记录库-apple.html"
INPUTS = ROOT / ".ember-codegraph-inputs"
HEADER = f"// Generated from {SOURCE.name}. Line numbers match the HTML. Edit the HTML."


class InlineScripts(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=False)
        self.javascript = False
        self.blocks = []

    def handle_starttag(self, tag, attrs):
        if tag == "script":
            attributes = dict(attrs)
            mime = (attributes.get("type") or "").split(";")[0].strip().lower()
            self.javascript = "src" not in attributes and mime in {
                "", "module", "text/javascript", "application/javascript",
            }

    def handle_endtag(self, tag):
        if tag == "script":
            self.javascript = False

    def handle_data(self, body):
        if self.javascript and body.strip():
            line, column = self.getpos()
            self.blocks.append((line, column, body))


def source_for_index(line, column, body):
    # CodeGraph indexes top-level declarations. Remove only the outer IIFE
    # delimiter lines in the generated view, retaining each real declaration.
    opener = re.match(r"\s*\(\s*\(\s*\)\s*=>\s*\{(?=[ \t]*\n)", body)
    if opener:
        closer = re.search(r"(?m)^[ \t]*\}\s*\)\(\);?\s*\Z", body)
        if not closer:
            raise ValueError(f"Unrecognized IIFE ending in script at line {line}")
        body = (re.sub(r"[^\n]", " ", opener.group()) + body[opener.end():closer.start()]
                + re.sub(r"[^\n]", " ", closer.group()))
    if line == 1:
        return " " * column + body
    return HEADER + "\n" * (line - 1) + " " * column + body


def write_if_changed(path, content):
    if path.exists() and path.read_text(encoding="utf-8") == content:
        return
    with tempfile.NamedTemporaryFile(
        mode="w", encoding="utf-8", newline="\n", dir=INPUTS, suffix=".tmp", delete=False,
    ) as temp:
        temp.write(content)
    try:
        os.replace(temp.name, path)
    finally:
        Path(temp.name).unlink(missing_ok=True)


def main():
    parser = InlineScripts()
    parser.feed(SOURCE.read_text(encoding="utf-8-sig"))
    parser.close()
    if not parser.blocks:
        raise SystemExit(f"No inline JavaScript found in {SOURCE.name}")

    files = {}
    for index, (line, column, body) in enumerate(parser.blocks, 1):
        namespace = re.search(r"\bwindow\.(Ember\w+)\s*=(?!=)", body)
        label = namespace[1] if namespace else "inline"
        files[INPUTS / f"{index:02}-{label}.js"] = source_for_index(line, column, body)

    INPUTS.mkdir(exist_ok=True)
    if os.name == "nt":
        subprocess.run(["attrib", "+H", str(INPUTS)], check=True)
    for path, content in files.items():
        write_if_changed(path, content)
    for old in INPUTS.glob("*.js"):
        if old not in files and old.read_text(encoding="utf-8").startswith(HEADER):
            old.unlink()

    cli = shutil.which("codegraph.cmd" if os.name == "nt" else "codegraph")
    if not cli:
        raise SystemExit("CodeGraph CLI is missing from PATH")
    subprocess.run([cli, "sync", str(ROOT)], check=True)
    print(f"Indexed {len(files)} inline scripts. Locations match the source HTML.")


if __name__ == "__main__":
    main()
