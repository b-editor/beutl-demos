"""Renders the films of the landing page with Beutl, and encodes them for the web."""

from concurrent.futures import ThreadPoolExecutor
import json
import re

from PIL import Image, ImageFilter

from . import beutl
from .common import CACHE, LANDING, MEDIA, ffmpeg
from .screens import WANTED, agent_job

# The pictures are sRGB, and the files say so. Without this browsers show them darker than Beutl does.
SRGB = "setparams=range=tv:color_primaries=bt709:color_trc=iec61966-2-1:colorspace=bt709"
COLOR = ["-color_primaries", "bt709", "-color_trc", "iec61966-2-1", "-colorspace", "bt709", "-color_range", "tv"]
STILLS = CACHE / "stills"
# The film of the nodes has what four of them show in a row below its picture.
NODE_PICTURES, NODE_PICTURE = 4, (360, 200)


def make_films(web, only, checkout, reuse):
    plan = json.loads((LANDING / "films.json").read_text())
    films, stills = plan["films"], plan["stills"]
    names = only or [*films, *stills, "map"]
    unknown = set(names) - {*films, *stills, "map"}
    if unknown:
        raise ValueError(f"Nothing is called {', '.join(sorted(unknown))}. There are: {', '.join([*films, *stills, 'map'])}")
    films = {name: film for name, film in films.items() if name in names}
    stills = {name: still for name, still in stills.items() if name in names}
    if not reuse:
        # The rocket in the smoke is taken from the sky.
        sky = {"layer-sky": plan["stills"]["layer-sky"]} if "layer-smoke" in stills else {}
        render(checkout, films, stills | sky, plan["renders"])

    pictures = web / "apps/web/public/img/landing"
    videos = web / "apps/web/public/film"
    videos.mkdir(parents=True, exist_ok=True)
    with ThreadPoolExecutor(2) as pool:
        jobs = [pool.submit(encode, film, videos / f"{name}.{kind}") for name, film in films.items() for kind in ("webm", "mp4") if kind in film]
        for job in jobs:
            print("  " + job.result(), flush=True)
    for name, film in films.items():
        if "poster" in film:
            save_poster(film, STILLS / f"{name}-poster.png", pictures / f"{name}.webp")
    for name, still in stills.items():
        save_still(name, still, pictures / f"{name}.webp")
    if "map" in names:
        save_map(pictures / "map")
    write_sizes(web, videos)


def prepare_sources(checkout, works):
    """The reel is cut from other films, so its screen shows nothing without them. Renders those that are missing."""
    options = json.loads((LANDING / "films.json").read_text())["renders"]
    missing = sorted({name for work in works for name in options.get(work, {}).get("after", []) if not (MEDIA / f"films/{name}.mp4").exists()})
    if missing:
        print(f"  Rendering first what the reel is cut from: {', '.join(missing)}", flush=True)
        render(checkout, {name: {"work": name} for name in missing}, {}, options)


def render(checkout, films, stills, options):
    """Renders the projects into landing/media/films. The reel is cut from the others, so it comes last."""
    works = {film[key] for film in films.values() for key in ("work", "above", "below") if key in film}
    works |= {name for work in tuple(works) for name in options.get(work, {}).get("after", [])}
    # A still of the reel only needs the others to be there.
    works |= {name for still in stills.values() for name in options.get(still["work"], {}).get("after", [])
              if not (MEDIA / f"films/{name}.mp4").exists()}
    last = sorted(work for work in works if "after" in options.get(work, {}))
    first = sorted(works - set(last))

    def job(work):
        if options.get(work, {}).get("kind") == "agent":
            # What the preview shows while an agent works, which only the app itself can say.
            return {**WANTED[work], **agent_job("ja"), "id": f"{work}-film", "film": True, "output": MEDIA / "films" / work}
        if options.get(work, {}).get("kind") == "nodes":
            return {**WANTED["nodes"], "id": work, "film": True, "to": 5, "frameRate": 24, "output": STILLS / work}
        return {"id": work, "kind": "film", "work": work, "output": MEDIA / "films" / work,
                "renderScale": options.get(work, {}).get("renderScale", 1)}

    def pictures(late):
        return [{"id": name, "kind": "still", "work": still["work"], "at": still["at"], "output": STILLS / name,
                 **({"only": still["only"]} if "only" in still else {})}
                for name, still in stills.items() if ("after" in options.get(still["work"], {})) == late]

    (MEDIA / "films").mkdir(parents=True, exist_ok=True)
    batches = [[job(work) for work in first[::2]], [job(work) for work in first[1::2]] + pictures(late=False)]
    # Two at a time: more do not make the GPU faster.
    with ThreadPoolExecutor(2) as pool:
        for batch in [pool.submit(beutl.run_jobs, checkout, "ja", jobs) for jobs in batches]:
            batch.result()
    beutl.run_jobs(checkout, "ja", [job(work) for work in last] + pictures(late=True))


def picture_filter(film, source="0:v"):
    width, height = film["size"]
    steps = [f"scale={width}:{height}:flags=lanczos"]
    if "crop" in film:
        steps.append("crop={}:{}".format(*film["crop"]))
    return f"[{source}]" + ",".join(steps)


def encode(film, path):
    inputs, start = [], film.get("start", 0)
    for work in filter(None, (film.get("above"), film["work"])):
        inputs += ["-ss", start, "-i", MEDIA / f"films/{work}.mp4"]
    if "above" in film:
        # The original is above the finished shot, and the page shows a part of each.
        graph = f"{picture_filter(film, '0:v')}[a];{picture_filter(film, '1:v')}[b];[a][b]vstack"
    elif "below" in film:
        width, height = NODE_PICTURE
        graph = f"{picture_filter(film)},format=yuv420p[film];"
        for index in range(NODE_PICTURES):
            inputs += ["-framerate", "24", "-i", STILLS / f"{film['below']}/{index}-%03d.png"]
            graph += f"[{index + 1}:v]scale={width}:{height}:flags=lanczos:out_color_matrix=bt709:out_range=tv,format=yuv420p[n{index}];"
        nodes = "".join(f"[n{index}]" for index in range(NODE_PICTURES))
        graph += f"{nodes}hstack={NODE_PICTURES}[nodes];[film][nodes]vstack=shortest=1"
    else:
        graph = picture_filter(film)
    if "skipFrames" in film:
        graph += f",trim=start_frame={film['skipFrames']},setpts=PTS-STARTPTS"
    sound = []
    if "sound" in film:
        inputs += ["-i", MEDIA / film["sound"]]
        sound = ["-map", "1:a", "-shortest", *(["-c:a", "libopus", "-b:a", "112k"] if path.suffix == ".webm" else ["-c:a", "aac", "-b:a", "128k"])]
    # The page scrubs through one of the films, which needs a key frame everywhere.
    gap = 1 if film.get("everyFrame") else 120
    if path.suffix == ".webm":
        codec = ["-c:v", "libsvtav1", "-preset", "5", "-crf", film["webm"], "-g", gap, "-pix_fmt", "yuv420p10le", "-svtav1-params", "tune=0:lp=4"]
    else:
        codec = ["-c:v", "libx264", "-preset", "slow", "-crf", film["mp4"], "-g", gap, "-threads", "4", "-pix_fmt", "yuv420p", "-movflags", "+faststart"]
    partial = path.with_name(f"partial-{path.name}")
    ffmpeg(*inputs, "-filter_complex", f"{graph},{SRGB}[v]", "-map", "[v]", *sound, *codec, *COLOR, partial)
    partial.replace(path)
    return f"{path.name}: {path.stat().st_size / 1e6:.1f} MB"


def save_poster(film, frame, path):
    # Seeking lands on the next frame, so this asks for a moment just before it.
    at = max(0, film.get("start", 0) + film["poster"]["at"] - .001) if film["poster"]["at"] else film.get("skipFrames", 0) / 30
    frame.parent.mkdir(parents=True, exist_ok=True)
    ffmpeg("-ss", f"{at:.3f}", "-i", MEDIA / f"films/{film['work']}.mp4", "-frames:v", "1", "-filter_complex",
           f"{picture_filter(film)},scale=in_color_matrix=bt709:out_range=pc,format=rgb24", frame)
    save_webp(Image.open(frame), path, film["poster"]["quality"])


def save_still(name, still, path):
    image = Image.open(STILLS / f"{name}.png")
    if name == "layer-smoke":
        image = add_rocket(image.convert("RGBA"), Image.open(STILLS / "layer-sky.png").convert("RGBA"))
    image = image.convert("RGBA" if "only" in still and name != "layer-sky" else "RGB")
    save_webp(image.resize(tuple(still["size"]), Image.LANCZOS), path, still["quality"])


def add_rocket(smoke, sky):
    """The shader of the smoke keeps what is bright. The rocket is before the sky too, so its darker parts are put back."""
    box = (925, 30, 985, 180)
    source, target = sky.load(), smoke.load()
    for y in range(box[1], box[3]):
        for x in range(box[0], box[2]):
            red, green, blue, _ = source[x, y]
            if red > blue * .98 and red + green + blue > 250:
                target[x, y] = (red, green, blue, 255)
    return smoke


def save_map(folder):
    """The channels that the page draws the map from. landing/art/blossom.webp has three above and three below."""
    folder.mkdir(parents=True, exist_ok=True)
    atlas = Image.open(LANDING / "art/blossom.webp").convert("RGB")
    width, height = atlas.width, atlas.height // 2
    above, below = atlas.crop((0, 0, width, height)).split(), atlas.crop((0, height, width, height * 2)).split()
    half = (width // 2, height // 2)
    for name, channel, size, quality in (("height", above[0], half, 88), ("light", above[2], half, 70), ("nx", below[0], half, 72), ("ny", below[1], half, 72),
                                         # The day changes slowly from place to place.
                                         ("day", above[1].filter(ImageFilter.GaussianBlur(10)), (width // 4, height // 4), 95)):
        save_webp(channel.resize(size, Image.LANCZOS), folder / f"{name}.webp", quality)


def save_webp(image, path, quality):
    path.parent.mkdir(parents=True, exist_ok=True)
    image.save(path, quality=quality, method=6)
    print(f"  {path.name}: {path.stat().st_size // 1024} KB", flush=True)


def write_sizes(web, videos):
    """The Worker answers range requests for the MP4 files and has their sizes in its code."""
    path = web / "apps/web/src/lib/worker-video-range.ts"
    text = path.read_text()
    for video in videos.glob("*.mp4"):
        text = re.sub(rf'("/film/{video.name}",\s*|"/film/{video.name}":\s*)[\d_]+', lambda match: f"{match[1]}{video.stat().st_size:_}", text)
    path.write_text(text)
