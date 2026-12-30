"""Paths, and running other programs."""

import os
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parents[2]
LANDING = ROOT / "landing"
CACHE = ROOT / ".cache/landing"
MEDIA = LANDING / "media"
FFMPEG = os.environ.get("BEUTL_DEMO_FFMPEG", "ffmpeg")


def run(args, *, cwd=None, env=None, capture=False):
    args = [str(arg) for arg in args]
    return subprocess.run(args, cwd=cwd, env=env, check=True, text=True,
                          stdout=subprocess.PIPE if capture else None).stdout


def ffmpeg(*args):
    run([FFMPEG, "-hide_banner", "-v", "error", "-y", *args])


def video_info(path):
    """(width, height, frames) of a video file."""
    text = run(["ffprobe", "-v", "error", "-select_streams", "v:0", "-count_packets", "-show_entries",
                "stream=width,height,nb_read_packets", "-of", "csv=p=0", path], capture=True)
    return tuple(int(value) for value in text.strip().rstrip(",").split(","))
