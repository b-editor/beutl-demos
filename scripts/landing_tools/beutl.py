"""The pinned Beutl, and running landing/harness in it."""

from contextlib import nullcontext
import json
import os
import re
import shutil
import signal
import subprocess
import tempfile
import threading
from pathlib import Path

from .common import CACHE, LANDING, MEDIA, run

HARNESS = "tests/LandingAssets"
AGAIN = threading.Lock()
# The languages of the site, and what the app calls them.
CULTURES = {"ja": "ja", "en": "en-US", "zh-CN": "zh-CN", "ko": "ko-KR", "es": "es", "de": "de", "fr": "fr", "it": "it",
            "pl": "pl", "pt-BR": "pt-BR", "ru": "ru", "tr": "tr", "vi": "vi"}


def prepare_checkout(revision=None, source=None):
    """A checkout of Beutl of its own, with the harness in it."""
    lock = json.loads((LANDING / "beutl.lock.json").read_text())
    revision = revision or lock["revision"]
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Use a full Beutl commit SHA, not a moving branch or tag.")
    checkout = CACHE / f"beutl-{revision}"
    if not checkout.exists():
        CACHE.mkdir(parents=True, exist_ok=True)
        # A checkout with this name is complete.
        with tempfile.TemporaryDirectory(dir=CACHE, prefix="prepare-") as temporary:
            run(["git", "init", "-q", temporary])
            run(["git", "remote", "add", "origin", lock["repository"]], cwd=temporary)
            run(["git", "fetch", "--depth=1", str(Path(source).resolve()) if source else "origin", revision], cwd=temporary)
            run(["git", "checkout", "-q", "--detach", revision], cwd=temporary)
            run(["git", "submodule", "update", "--init", "--recursive", "--depth=1"], cwd=temporary)
            Path(temporary).rename(checkout)
    target = checkout / HARNESS
    target.mkdir(exist_ok=True)
    for file in (LANDING / "harness").iterdir():
        copy_if_changed(file.read_bytes(), target / file.name)
    # The styles of the app: the same file, for another class in another assembly.
    app = (checkout / "src/Beutl/App.axaml").read_text(encoding="utf-8-sig")
    app = app.replace('x:Class="Beutl.App"', 'x:Class="Beutl.LandingAssets.LandingApp"').replace('Source="/', 'Source="avares://Beutl/')
    copy_if_changed(app.encode(), target / "LandingApp.axaml")
    return checkout


def copy_if_changed(content, path):
    # An unchanged file keeps its time, and with it what was built from it.
    if not path.exists() or path.read_bytes() != content:
        path.write_bytes(content)


def strings(checkout, language):
    """What the app writes in Japanese -> what it writes in this language."""
    def read(path):
        if not path.exists():
            return {}
        return dict(re.findall(r'<data name="([^"]+)"[^>]*>\s*<value>([^<]*)</value>', path.read_text(encoding="utf-8-sig")))

    result = {}
    for japanese in sorted((checkout / "src/Beutl.Language").glob("*.ja.resx")):
        name = japanese.name.removesuffix(".ja.resx")
        translated = {**read(japanese.with_name(f"{name}.resx")), **read(japanese.with_name(f"{name}.{CULTURES[language]}.resx"))}
        for key, text in read(japanese).items():
            result.setdefault(text, text if language == "ja" else translated.get(key, text))
    return result


def run_jobs(checkout, language, jobs):
    """Runs jobs, and again those that failed: on a busy machine a frame can come too late, or the GPU gives up."""
    for attempt in range(5):
        if not jobs:
            return
        # One at a time, or those that were too much for the GPU together meet again.
        with AGAIN if attempt else nullcontext():
            done, log = run_session(checkout, language, jobs)
        jobs = [job for job in jobs if job["id"] not in done]
        if jobs:
            print(f"  Failed in {language}: {', '.join(job['id'] for job in jobs)}", flush=True)
    if jobs:
        raise RuntimeError(f"Beutl could not make every file in {language}; see {log}")


def copy_work(job, folder):
    """The app remembers views and saves what a drag changes, so every job gets a project of its own."""
    # The projects find their footage by a relative path, so all of them are at the same depth.
    copy = folder / "works" / job["id"].replace("/", "-")
    shutil.copytree(LANDING / "works" / job["work"], copy)
    (copy / "resources").mkdir()
    (copy / "resources/fonts").symlink_to(MEDIA / "fonts")
    return copy / f"{job['work']}.bep"


def run_session(checkout, language, jobs):
    """Runs jobs in one session of the app. A job names a project in landing/works as "work". Returns the ones that are done."""
    CACHE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=CACHE, prefix=f"run-{language}-") as folder:
        folder = Path(folder)
        (folder / "media").symlink_to(MEDIA)
        names = LANDING / f"names/{language}.json"
        request = {"culture": CULTURES[language], "names": json.loads(names.read_text()) if names.exists() else {}, "jobs": [
            {**{key: value for key, value in job.items() if key != "work"}, "project": str(copy_work(job, folder)),
             "output": str(job["output"])} for job in jobs]}
        file = folder / "request.json"
        file.write_text(json.dumps(request, ensure_ascii=False))
        if shutil.which("cslive"):
            command = ["cslive", "--native", HARNESS, file]
        else:
            command = ["dotnet", "run", "-c", "Release", "--project", HARNESS, "--", file]
        log = CACHE / f"logs/{language}-{jobs[0]['id'].replace('/', '-')}.log"
        log.parent.mkdir(exist_ok=True)
        with open(log, "w") as output:
            # In a group of its own, because the app is a child of the command.
            process = subprocess.Popen([str(part) for part in command], cwd=checkout, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                       text=True, start_new_session=True)
            done = set()
            try:
                for line in process.stdout:
                    output.write(line)
                    if "Lost VkDevice" in line or "MTLCommandBufferErrorDomain" in line:
                        # The GPU had too much to do at once. Nothing after this is right, or the app waits for ever, so it is done again.
                        break
                    match = re.match(rf"{CULTURES[language]} (\S+) [\d.]+ s$", line)
                    if match:
                        done.add(match[1])
                        print("  " + line.rstrip(), flush=True)
                else:
                    process.wait()
            finally:
                if process.poll() is None:
                    os.killpg(process.pid, signal.SIGKILL)
                    process.wait()
        return done, log
