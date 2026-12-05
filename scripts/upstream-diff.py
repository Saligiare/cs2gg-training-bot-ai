"""Print the Smarter-Bot source delta from the exact upstream commit."""

import json
import shutil
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
UPSTREAM = "https://github.com/ed0ard/CS2-Smarter-Bot.git"
COMMIT = json.loads((ROOT / "manifest.json").read_text(encoding="utf-8"))["sources"]["BotState"]

with tempfile.TemporaryDirectory(prefix="cs2gg-smarter-diff-") as scratch:
    work = Path(scratch)
    upstream = work / "upstream"
    upstream.mkdir()
    subprocess.run(["git", "init", "--quiet"], cwd=upstream, check=True)
    subprocess.run(["git", "fetch", "--quiet", "--depth", "1", UPSTREAM, COMMIT], cwd=upstream, check=True)
    subprocess.run(["git", "checkout", "--quiet", "--detach", "FETCH_HEAD"], cwd=upstream, check=True)
    for name, source in (("ed0ard", upstream), ("cs2gg", ROOT / "smarter")):
        target = work / name
        target.mkdir()
        for path in sorted(source.iterdir()):
            if path.is_file() and (path.suffix in {".cs", ".csproj"} or path.name == "LICENSE"):
                shutil.copyfile(path, target / path.name)
    diff = subprocess.run(["git", "diff", "--no-index", "--", "ed0ard", "cs2gg"], cwd=work)
    if diff.returncode > 1:
        raise SystemExit(diff.returncode)
