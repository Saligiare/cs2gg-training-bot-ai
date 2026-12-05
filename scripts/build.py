"""Build the managed plugins against their pinned upstream API assemblies."""

import argparse
import gzip
import hashlib
import json
import shutil
import subprocess
import tempfile
from pathlib import Path, PurePosixPath
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
CACHE = ROOT / ".cache"
MANIFEST = json.loads((ROOT / "manifest.json").read_text(encoding="utf-8"))
BOT_API = "addons/counterstrikesharp/shared/BotControllerApi/BotControllerApi.dll"
CSS_API_PREFIX = "addons/counterstrikesharp/api/"
SAMPLE = ROOT / "data" / "sample.json"
PLUGINS = (("smarter", "BotState"), ("bridge", "CS2GGTrainingAim"))


def sha256(path):
    with path.open("rb") as contents:
        return hashlib.file_digest(contents, "sha256").hexdigest()


def archive_for(spec, name, provided):
    if provided:
        path = provided.resolve()
    else:
        CACHE.mkdir(exist_ok=True)
        path = CACHE / name
        if not path.is_file():
            with tempfile.TemporaryDirectory(dir=CACHE) as scratch:
                pending = Path(scratch) / name
                subprocess.run(
                    ["curl", "--fail", "--location", "--retry", "2", "--output",
                     str(pending), spec["archiveUrl"]], check=True,
                )
                if sha256(pending) != spec["archiveSha256"]:
                    raise ValueError(f"Unexpected download SHA-256 for {name}")
                pending.replace(path)
    if sha256(path) != spec["archiveSha256"]:
        raise ValueError(f"Unexpected SHA-256 for {path}")
    return path


def extract_apis(css_archive, bot_archive, work):
    css = work / "css-api"
    css.mkdir()
    with ZipFile(css_archive) as upstream:
        for entry in upstream.namelist():
            if entry.startswith(CSS_API_PREFIX):
                relative = entry.removeprefix(CSS_API_PREFIX)
                if relative.endswith(".dll") and len(PurePosixPath(relative).parts) == 1:
                    (css / relative).write_bytes(upstream.read(entry))
    if not (css / "CounterStrikeSharp.API.dll").is_file():
        raise ValueError("Pinned CounterStrikeSharp archive has no managed API")

    bot = work / "BotControllerApi.dll"
    with ZipFile(bot_archive) as upstream:
        bot.write_bytes(upstream.read(BOT_API))
    return css, bot


def prepare_data(target, supplied):
    sample = json.loads(SAMPLE.read_text(encoding="utf-8"))
    target.mkdir()
    for name, value in sample.items():
        output = target / name
        if supplied:
            source = supplied / name
            with gzip.open(source, "rt", encoding="utf-8") as stream:
                if not isinstance(json.load(stream), dict):
                    raise ValueError(f"Expected an object in {source}")
            shutil.copyfile(source, output)
        else:
            raw = (json.dumps(value, separators=(",", ":")) + "\n").encode()
            with output.open("wb") as file, gzip.GzipFile(filename="", mode="wb", fileobj=file, mtime=0) as stream:
                stream.write(raw)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--css-archive", type=Path, help="Use a local copy of the pinned CounterStrikeSharp ZIP.")
    parser.add_argument("--bot-archive", type=Path, help="Use a local copy of the pinned Bot Improver ZIP.")
    parser.add_argument("--data-dir", type=Path, help="Directory containing the four authorized runtime input files.")
    parser.add_argument("--output", type=Path, default=ROOT / "dist")
    args = parser.parse_args()
    css_archive = archive_for(MANIFEST["counterStrikeSharp"], "counterstrikesharp-1.0.381.zip", args.css_archive)
    bot_archive = archive_for(MANIFEST, "bot-improver-1.4.9.zip", args.bot_archive)

    with tempfile.TemporaryDirectory(prefix="cs2gg-training-bot-ai-") as scratch:
        work = Path(scratch).resolve()
        data = work / "data"
        prepare_data(data, args.data_dir)
        css, bot = extract_apis(css_archive, bot_archive, work)
        payload = work / "dist"
        for folder, name in PLUGINS:
            project = ROOT / folder / f"{name}.csproj"
            destination = payload / "addons/counterstrikesharp/plugins" / name
            intermediate = work / "obj" / name
            subprocess.run([
                "dotnet", "build", str(project), "--configuration", "Release", "--nologo",
                f"-p:BaseIntermediateOutputPath={intermediate.as_posix()}/",
                f"-p:AimAiBuildRoot={work}",
                "-p:Deterministic=true", "-p:DebugType=embedded",
                f"-p:AimAiApiDirectory={css}", f"-p:AimAiControllerApi={bot}",
                f"-p:AimAiDataDirectory={data}", "--output", str(destination),
            ], cwd=ROOT, check=True)
        provenance = {
            "data": "caller-supplied" if args.data_dir else "synthetic-example",
            "inputs": {p.name: sha256(p) for p in sorted(data.iterdir())},
            "files": {p.relative_to(payload).as_posix(): sha256(p)
                      for p in sorted(payload.rglob("*")) if p.is_file()},
        }
        (payload / "build-info.json").write_text(json.dumps(provenance, indent=2) + "\n", encoding="utf-8")
        shutil.copytree(payload, args.output, dirs_exist_ok=True)
    print(f"Built managed plugins in {args.output.resolve()}")


if __name__ == "__main__":
    main()
