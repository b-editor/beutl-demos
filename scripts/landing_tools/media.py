"""Fetches and prepares the files that the projects in landing/works use, into landing/media (not in Git)."""

from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import shutil
import urllib.request

from PIL import Image

from .common import LANDING, MEDIA, ffmpeg, video_info
from .watch import build_watch

ART = LANDING / "art"
# The footage is cut to what the films use. It is encoded with little loss and many key frames, to seek quickly.
FOOTAGE_CODEC = ["-an", "-c:v", "libx264", "-preset", "fast", "-crf", "11", "-g", "12", "-pix_fmt", "yuv420p"]


def prepare_media():
    wanted = json.loads((LANDING / "media.json").read_text())
    with ThreadPoolExecutor(4) as pool:
        jobs = [pool.submit(fetch_footage, name, entry) for name, entry in wanted["footage"].items()]
        jobs += [pool.submit(download, entry, MEDIA / "fonts" / name) for name, entry in wanted["fonts"].items()]
        jobs += [pool.submit(download, entry, MEDIA / "watch/source" / name) for name, entry in wanted["watch"].items()]
        for job in jobs:
            job.result()

    # The launch pad before the smoke, which keeps the tower in front of the title.
    make(MEDIA / "footage/clean.png", lambda path: ffmpeg("-i", MEDIA / "footage/ig_wide.mp4", "-frames:v", "1", path))
    make(MEDIA / "blossom.png", lambda path: Image.open(ART / "blossom.webp").save(path, compress_level=1))
    make(MEDIA / "reel.wav", lambda path: ffmpeg("-i", ART / "reel.flac", path))
    make(MEDIA / "watch/env_b.jpg", lambda path: shutil.copyfile(ART / "studio.jpg", path))
    build_watch(MEDIA / "watch/source", ART, MEDIA / "watch")


def make(path, write):
    """Writes a file under another name first, so that a file that exists is complete."""
    if path.exists():
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    partial = path.with_name("partial-" + path.name)
    write(partial)
    partial.replace(path)
    print(f"  Prepared {path.parent.name}/{path.name}", flush=True)


def fetch_footage(name, entry):
    path = MEDIA / "footage" / name

    def write(partial):
        if "filter" not in entry:
            download({"url": entry["url"]}, partial)
        else:
            cut = [part for key, option in (("start", "-ss"), ("length", "-t")) if key in entry for part in (option, entry[key])]
            ffmpeg(*cut, "-i", entry["url"], "-vf", entry["filter"], *FOOTAGE_CODEC, partial)
        width, height, frames = video_info(partial)
        # Another version of FFmpeg can cut one frame earlier or later.
        if (width, height) != (entry["width"], entry["height"]) or abs(frames - entry["frames"]) > 2:
            raise RuntimeError(f"{name} is {width}x{height} with {frames} frames; the source has changed.")

    make(path, write)


def download(entry, path):
    if path.exists():
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    partial = path.with_name("download-" + path.name)
    request = urllib.request.Request(entry["url"], headers={"User-Agent": "beutl-demos"})
    with urllib.request.urlopen(request, timeout=60) as response, open(partial, "wb") as file:
        shutil.copyfileobj(response, file)
    if "sha256" in entry and hashlib.sha256(partial.read_bytes()).hexdigest() != entry["sha256"]:
        raise RuntimeError(f"{entry['url']} has changed.")
    partial.replace(path)
