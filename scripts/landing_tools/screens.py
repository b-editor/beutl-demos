"""Makes the screens of Beutl on the landing page: the captures, and from them the files for beutl-web."""

from concurrent.futures import ProcessPoolExecutor, ThreadPoolExecutor
import json
import pickle
import re
import shutil

from PIL import Image

from . import beutl
from .common import CACHE, LANDING, ROOT
from .layout import Layout
from .parts import Drag, EditorParts, box_and_size, find_areas, find_shapes
from .svg_read import Runs, Screen, move
from .svg_write import SvgWriter
from .tracks import Recording, Translation, save_track, translate

SIZE = "サイズ"
CAPTURES = CACHE / "screens"
WANTED = json.loads((LANDING / "screens.json").read_text())
# What the agent and the person who works with it say, and what the elements are called.
AGENT = json.loads((LANDING / "agent.json").read_text())
# The languages have the same pictures and the same easings.
PICTURE = (240, 135)
# See AgentFilm.cs.
AGENT_RATE = 15


def is_editor(name):
    """A whole editor that plays. It is recorded in Japanese only, because the recording takes minutes."""
    return "play" in WANTED[name] and WANTED[name]["kind"] == "editor"


def prefix_of(name):
    """The page has all screens in one document, so the names in each are its own."""
    return "m" + chr(ord("a") + list(WANTED).index(name))


def make_screens(web, languages, only, checkout, reuse):
    unknown = set(only) - set(WANTED)
    if unknown:
        raise ValueError(f"No screen is called {', '.join(sorted(unknown))}. There are: {', '.join(WANTED)}")
    names = [name for name in WANTED if name in (only or WANTED)]
    # Two parts of the page can come from one capture.
    captured = [name for name in WANTED if name in {WANTED[name].get("same", name) for name in names}]
    if not reuse:
        # Captures of another Beutl can differ.
        revision = CAPTURES / "revision.txt"
        if not revision.exists() or revision.read_text() != checkout.name:
            shutil.rmtree(CAPTURES, ignore_errors=True)
            CAPTURES.mkdir(parents=True)
            revision.write_text(checkout.name)
        capture(checkout, languages, captured)
    for name in names:
        if is_editor(name):
            record(name)
    with ProcessPoolExecutor(4) as pool:
        jobs = [pool.submit(convert, language, name, beutl.strings(checkout, language), web)
                for language in languages for name in names if name != "launch-drag"]
        for job in jobs:
            print("  " + job.result(), flush=True)
    if "effects" in names and "ja" in languages:
        save_entries(web)
    if "agent" in names:
        save_agent_pictures(web)
    write_page_layout(web)


def capture(checkout, languages, names):
    playing = [name for name in names if is_editor(name)]

    def job_of(name, **changes):
        job = {**WANTED[name], "id": name, **changes}
        start, end, rate = job.pop("play", (None, None, None))
        for key in ("view", "limit"):
            job.pop(key, None)
        if job["kind"] == "play":
            return {**job, "at": start, "to": end, "frameRate": rate}
        return job if rate is None or is_editor(name) else {**job, "from": start, "to": end, "frameRate": rate}

    def jobs_of(language, chosen):
        strings = beutl.strings(checkout, language)
        jobs = []
        for name in chosen:
            job = job_of(name, output=CAPTURES / language / name)
            # The pictures are the same in every language.
            if name == "effects" and language == "ja":
                job["pictures"] = True
            if job["kind"] == "agent":
                job |= agent_job(language)
            for key in ("expand", "field"):
                if key in job:
                    job[key] = strings[job[key]]
            jobs.append(job)
        return jobs

    for folder in [CAPTURES / language / f"{name}-{kind}" for language in languages for name in names for kind in ("play", "motion")
                   if not (kind == "play" and is_editor(name) and language != "ja")] + [
                       CAPTURES / language / "launch-drag" for language in languages if "launch" in names]:
        shutil.rmtree(folder, ignore_errors=True)
    batches = [("ja", [job_of(name, kind="play", id=f"{name}-play", output=CAPTURES / "ja" / f"{name}-play")]) for name in playing]
    needed = {"ja": [name for name in names if is_editor(name) or "ja" in languages]} | {
        language: names for language in languages if language != "ja"}
    for language, chosen in needed.items():
        if "launch" in chosen and "launch-drag" not in chosen:
            chosen = [*chosen, "launch-drag"]
        batches.append((language, jobs_of(language, chosen)))
    # More than this many at a time and the GPU runs out of time.
    with ThreadPoolExecutor(3) as pool:
        for job in [pool.submit(beutl.run_jobs, checkout, language, jobs) for language, jobs in batches]:
            job.result()

    # Now and then a thumbnail is missing. The same screen has as many pictures in every language, also in those of the last run.
    for _ in range(3):
        counts = {(language, name): count_pictures(CAPTURES / language / f"{name}.svg")
                  for language, chosen in needed.items() for name in chosen if name != "launch-drag"}
        most = {name: max(count_pictures(svg) for svg in CAPTURES.glob(f"*/{name}.svg")) for _, name in counts}
        missing = [(language, name) for (language, name), count in counts.items() if count < most[name]]
        if not missing:
            return
        for language in {language for language, _ in missing}:
            again = [name for other, name in missing if other == language]
            print(f"  Again in {language}, because pictures are missing: {', '.join(again)}", flush=True)
            beutl.run_jobs(checkout, language, jobs_of(language, again))
    print("  Some screens still have fewer pictures than in other languages; look at them.", flush=True)


def agent_job(language):
    return {"assets": str(LANDING.parent / "assets"), "texts": AGENT[language]}


def count_pictures(svg):
    return svg.read_text().count("<use")


def record(name):
    """Reads the frames of a playing editor once, for all languages."""
    start, _, rate = WANTED[name]["play"]
    folder = CAPTURES / f"ja/{name}-play"
    recording = Recording(folder, prefix_of(name), Layout(CAPTURES / f"ja/{name}.layout.json"), rate, start)
    folder.with_suffix(".pickle").write_bytes(pickle.dumps(recording))


def load(language, name):
    base = CAPTURES / language / name
    runs = Runs(base.with_suffix(".runs.json"))
    return Screen(base.with_suffix(".svg"), runs), runs, Layout(base.with_suffix(".layout.json"))


def convert(language, name, strings, web):
    folder = web / "apps/web/public/img/landing/ui"
    output = folder / language
    output.mkdir(parents=True, exist_ok=True)
    wanted = {**WANTED[WANTED[name].get("same", name)], **WANTED[name]}
    source_name = wanted.get("same", name)
    screen, runs, layout = load(language, source_name)
    view = view_of(wanted, screen, layout, strings)
    # What moves is on the still as well, at the moment of the still.
    moving, track = [], None
    if is_editor(name):
        start, _, rate = wanted["play"]
        source, source_runs, source_layout = load("ja", name)
        recording = pickle.loads((CAPTURES / f"ja/{name}-play.pickle").read_bytes())
        translation = Translation(source_layout, layout, strings)
        shown = recording.only(lambda box: (offset := translation.offset(box)) is not None and within(view)(
            (box[0] + offset[0], box[1] + offset[1], box[2] + offset[0], box[3] + offset[1])))
        track = shown.track() if language == "ja" else translate(shown, translation, source_runs, runs, source, screen)
        picture = source_layout.one("BitmapView")
        for _, kind, box, color in recording.frames[round((wanted["at"] - start) * rate)]:
            offset = translation.offset(box)
            # The page never shows what the still has over its picture.
            if offset is not None and not picture.contains(box, slack=9):
                moving.append((kind, [box[0] + offset[0], box[1] + offset[1], box[2] + offset[0], box[3] + offset[1]], color))
    elif wanted["kind"] == "agent":
        # Of several parts that the page shows, each has its own track.
        recording = Recording(CAPTURES / language / f"{source_name}-play", prefix_of(name), layout, AGENT_RATE, share_lines=True)
        track = recording.only(within(view)).track()
        moving = [shape[1:] for shape in recording.frames[0]]
    elif "play" in wanted:
        start, _, rate = wanted["play"]
        recording = Recording(CAPTURES / language / f"{source_name}-play", prefix_of(name), None, rate, start)
        track = recording.only(within(view)).track()
        moving = [shape[1:] for shape in recording.frames[round((wanted["at"] - start) * rate)]]
    elif "motion" in wanted:
        motion = CAPTURES / language / f"{name}-motion"
        about = json.loads((motion / "motion.json").read_text())
        recording = Recording(motion, prefix_of(name), None, about["frameRate"])
        if wanted["motion"] == "library":
            save_track(library_of(recording, json.loads((motion / "examples.json").read_text()), layout, screen, view), output / f"{name}.json")
        else:
            track = {**recording.only(within(view)).track(), "beats": [[round(value, 3) for value in beat] for beat in about["beats"]]}
            moving = [shape[1:] for shape in recording.frames[0]]
    if track:
        save_track(track, output / f"{name}.json")

    if name == "launch":
        size = strings[SIZE]
        parts = EditorParts(CAPTURES / language / "launch.svg", runs, layout, moving, size)
        drag = Drag(CAPTURES / language / "launch-drag", Runs(CAPTURES / language / "launch-drag/runs.json"))
        parts.write(output / "editor.svg", output / "editor.json", drag)
        if language == "ja":
            drag.save_pictures(parts.picture, folder / "lettering.webp", folder / "still.webp")
        if language == "en":
            # What search engines show for the app.
            picture = Image.open(CAPTURES / "en/launch.png").convert("RGB").resize((1600, 900), Image.LANCZOS)
            picture.save(web / "apps/web/public/img/editor-screenshot.webp", quality=82, method=6)
        return f"{language} editor: {len(parts.pieces)} pieces, {(output / 'editor.svg').stat().st_size // 1024} KB"

    path = output / f"{name}.svg"
    write_screen(screen, runs, path, view, layout if is_editor(name) or wanted["kind"] == "agent" else None, [
        shape for shape in moving if within(view)(shape[1])])
    return f"{language} {name}: {path.stat().st_size // 1024} KB"


def within(view):
    left, top, width, height = view
    return lambda box: box[0] < left + width and box[2] > left and box[1] < top + height and box[3] > top


def view_of(wanted, screen, layout, strings):
    """The part of the capture that the page shows: left, top, width and height."""
    view = wanted.get("view")
    if isinstance(view, list):
        return 0, 0, *view
    if view in ("effects", "equalizer"):
        # The list of effects, with the same room on all sides. Its heading and its last row have some of their own.
        section = layout.one("ObjectListSection", "root")
        bottom = section.bottom + 15 if view == "effects" else layout.one("EqualizerPropertiesEditor").bottom + 12
        return section.left - 16, section.top - 5, section.width + 32, bottom - section.top + 5
    if view == "agent":
        tab = layout.one("AgentTabView")
        return tab.left, tab.top, tab.width, tab.height
    if view == "timeline":
        # From the ruler to the last layer that has an element, and one more.
        panel, ruler = layout.one("TimelineTabView"), layout.one("Border", "RulerBar")
        layers = sorted(layout.all("LayerHeader"), key=lambda layer: layer.top)
        used = max(control.bottom for control in layout.all("ElementView"))
        last = next(layer for layer in layers if layer.top > used - 2)
        return panel.left, ruler.top, panel.width, last.bottom - ruler.top
    if view == "rows":
        # Down to the last row that is shown whole. In some languages a label takes the place of two.
        rows = [row for row in layout.all("PropertyLinkRow") + layout.all("ObjectRowHost") if row.bottom < wanted["limit"]]
        return 0, 0, screen.width, max(row.bottom for row in rows) + 14
    if view in ("scene", "camera"):
        camera = next(editor for editor in layout.all("CoreObjectEditor")
                      if any(editor.contains(label.box) for label in layout.all("TrimmedTextBlock") if label.text == strings[wanted["expand"]]))
        if view == "scene":
            return 0, 0, screen.width, camera.top - 6
        # The position is the first row with names over its fields, and the target is the next.
        rows = sorted((row for row in layout.all("PropertyLinkRow") if camera.contains(row.box)), key=lambda row: row.top)
        position = next(index for index, row in enumerate(rows) if row.height > 44)
        # The next row begins below them without its text.
        return 0, camera.top - 14, screen.width, rows[position + 1].bottom - camera.top + 22
    return 0, 0, screen.width, screen.height


def library_of(recording, examples, layout, screen, view):
    """Where the entries are, what appears on one under the pointer, and the curve of each easing."""
    entries = [entry for entry in layout.all("LibraryEntryControl") if entry.top < view[1] + view[3]]
    pictures = [next(box for box in layout.all("LibraryPicture") if entry.contains(box.box)) for entry in entries]
    # Only the shapes that were not there without the pointer, without the dot of an easing, which moves.
    before = {shape[0] for shape in recording.frames[0]}
    over = [["".join(shape[0] for shape in frame if shape[0] not in before and shape[1] != "ellipse"), round(pictures[index].left, 2), round(pictures[index].top, 2)]
            for index, frame in zip(examples, recording.frames[1:]) if index < len(entries)]
    sizes = [(pictures[index].width, pictures[index].height) for index in examples if index < len(entries)]
    result = {"entries": [[round(value, 2) for value in (box.left, box.top, box.width, box.height)] + [
                  min(range(len(sizes)), key=lambda at: abs(sizes[at][0] - box.width) + abs(sizes[at][1] - box.height))] for box in pictures],
              "over": over, "defs": recording.definitions("".join(markup for markup, *_ in over))}
    # The app draws a curve as sixty lines.
    curves = [[shape for shape in screen.shapes if shape["kind"] == "path" and box.contains(shape["visible"])
               and [command for subpath in shape["path"] for command, _ in subpath].count("L") == 60] for box in pictures]
    if all(curves):
        result["curves"] = [[[round(value, 1) for value in move(curve[0]["matrix"], *points[-1])] for subpath in curve[0]["path"] for _, points in subpath if points]
                            for curve in curves]
    return result


def save_entries(web):
    """The pictures that the effects play under the pointer, eight in a row, at half the frame rate of the app."""
    motion = CAPTURES / "ja/effects-motion"
    folder = web / "apps/web/public/img/landing/ui/effects"
    shutil.rmtree(folder, ignore_errors=True)
    folder.mkdir(parents=True)
    entries = {}
    for index, about in json.loads((motion / "entries.json").read_text()).items():
        sheet = Image.open(motion / f"entry-{int(index):03}.png").convert("RGB")
        width, height = sheet.width // about["columns"], sheet.height // -(-about["count"] // about["columns"])
        chosen = range(about["first"] % 2, about["count"], 2)
        result = Image.new("RGB", (PICTURE[0] * 8, PICTURE[1] * -(-len(chosen) // 8)))
        for place, frame in enumerate(chosen):
            left, top = frame % about["columns"] * width, frame // about["columns"] * height
            picture = sheet.crop((left, top, left + width, top + height)).resize(PICTURE, Image.LANCZOS)
            result.paste(picture, (place % 8 * PICTURE[0], place // 8 * PICTURE[1]))
        result.save(folder / f"{index}.webp", quality=52, method=6)
        entries[index] = [len(chosen), about["first"] // 2]
    print(f"  {len(entries)} effects: {sum(file.stat().st_size for file in folder.iterdir()) // 1024} KB", flush=True)
    (folder / "effects.json").write_text(json.dumps(entries, separators=(",", ":")))


def save_agent_pictures(web):
    """The mark of the agent, and the looks of the end that it offers."""
    folder = web / "apps/web/public/img/landing/ui/agent"
    folder.mkdir(parents=True, exist_ok=True)
    for file in sorted((CAPTURES / "ja/agent-pictures").glob("*.png")):
        picture = Image.open(file)
        # Twice as large as in the app at most.
        picture.thumbnail((64, 64) if picture.width == picture.height else (480, 270), Image.LANCZOS)
        picture.save(folder / f"{file.stem}.webp", quality=80, method=6)


def write_screen(screen, runs, path, view, playing, moving):

    writer = SvgWriter(runs)
    hidden = {id(shape) for shape in find_shapes(screen.shapes, moving)}
    picture = playing.one("BitmapView").box if playing else None
    for shape in screen.shapes:
        box = shape["visible"]
        if box[0] >= view[0] + view[2] or box[2] <= view[0] or box[1] >= view[1] + view[3] or box[3] <= view[1]:
            continue
        # The page puts a video in the place of the preview, and the track draws what is on it.
        if id(shape) in hidden or picture and (picture[0] - 9 <= box[0] and box[2] <= picture[2] + 9
                        and picture[1] - 9 <= box[1] and box[3] <= picture[3] + 9):
            continue
        writer.add(shape)
    path.write_text(writer.document(view))


def write_page_layout(web):
    """How large the screens are and where things are on them, which the page needs before it has loaded one."""
    file = web / "apps/web/src/components/landing/screen-layout.json"
    # What was not captured this time or before stays as it is.
    result = json.loads(file.read_text()) if file.exists() else {}
    result, parts = {name: value for name, value in result.items() if name in {*WANTED, "parts", "nodes"}}, {}
    for name in WANTED:
        path = CAPTURES / f"ja/{name}.layout.json"
        if name == "launch-drag":
            continue
        if (is_editor(name) or WANTED[name].get("kind") == "agent") and "view" not in WANTED[name]:
            if not path.exists():
                continue
            layout = Layout(path)
            window = layout.one("EditView")
            result[name] = {"width": window.width, "height": window.height, "picture": box_and_size(layout.one("BitmapView").box)}
            if name == "launch":
                result[name]["panels"] = {panel: box_and_size(area) for panel, area in find_areas(layout).items()}
            continue
        for svg in sorted((web / "apps/web/public/img/landing/ui").glob(f"*/{name}.svg")):
            with open(svg) as start:
                view = [float(value) for value in re.search(r'viewBox="([^"]+)"', start.read(300))[1].split()]
            parts.setdefault(name, {})[svg.parent.name] = [int(value) if value == int(value) else value for value in view]
    # Most parts are the same in every language.
    result["parts"] = {name: next(iter(boxes.values())) if len({str(box) for box in boxes.values()}) == 1 else boxes for name, boxes in parts.items()}
    for name, control in (("waveform", "WaveformControl"), ("vectorscope", "VectorscopeControl")):
        path = CAPTURES / f"ja/{name}.layout.json"
        if not path.exists():
            continue
        scope, margin = Layout(path).one(control), 32
        plot = [scope.left + margin, scope.top, scope.width - margin, scope.height - margin]
        if name == "vectorscope":
            side = min(plot[2:])
            plot = [plot[0] + (plot[2] - side) / 2, plot[1], side, side]
        result[name] = [round(value, 2) for value in plot]
    # The pictures on the nodes, in the order in which the film has them; see films.py. A title of two lines moves them.
    for name in ("nodes", "nodes-narrow"):
        for path in sorted(CAPTURES.glob(f"*/{name}.layout.json")):
            pictures = [box_and_size(view.box) for view in Layout(path).all("BitmapView")]
            result.setdefault("nodes", {}).setdefault(name, {})[path.parent.name] = pictures
    # A box takes one line, not four.
    text = re.sub(r"\[\s+([\d.,\s-]+?)\s+\]", lambda box: f"[{' '.join(box[1].split())}]", json.dumps(result, indent=2))
    file.write_text(text + "\n")
