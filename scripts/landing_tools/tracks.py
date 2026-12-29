"""What moves on the screen of a playing editor, for each frame: fields, the playhead, the time and the selection.

The app is recorded once, in Japanese. In other languages the same values change, but the fields stand elsewhere, and a
number can have a decimal comma, so the recording is moved to where they are.
"""

from concurrent.futures import ProcessPoolExecutor
from copy import copy
import json
from multiprocessing import parent_process
import re

from .svg_read import Runs, Screen, color_of
from .svg_write import SvgWriter, text_of

MARK = "\x01"
# A number of an element, or the glyph or line of text that it refers to. Numbers in a color or an id are not separate values.
VALUE = re.compile(r'(?<![#\w])-?(?:\d+\.?\d*|\.\d+)|(?<=[gr])\d+_\d+(?=")|(?<=[a-zA-Z])-?(?:\d+\.?\d*|\.\d+)(?=[ ,)HVZLQCahvM"])')


class Recording:
    """The shapes that change while the editor plays, or while someone uses a panel."""

    def __init__(self, folder, name, layout, frame_rate, start=0, share_lines=None):
        """layout: of the whole editor, or None for a panel, which has no preview and is recorded in every language.
        share_lines: see SvgWriter. It pays when there is much text, or the same again."""
        self.name, self.layout, self.frame_rate, self.start = name, layout, frame_rate, start
        self.runs = Runs(folder / "runs.json")
        # The screens are converted four at a time already.
        with ProcessPoolExecutor(2 if parent_process() else 6, initializer=start_reader, initargs=(
                folder / "runs.json", name, layout and picture_box(layout), not layout if share_lines is None else share_lines)) as pool:
            frames = list(pool.map(read_frame, sorted(folder.glob("[0-9]*.svg")), chunksize=8))
        self.clips, self.gradients, self.lines = ({text: identity for frame in frames for text, identity in frame[1 + index].items()} for index in range(3))
        still = keep_order([shapes for shapes, *_ in frames], set.intersection(*({shape[0] for shape in shapes} for shapes, *_ in frames)))
        fields = list(layout.fields().values()) if layout and layout.all("ElementPropertyTabView") else []
        # Each frame: (markup, kind, visible box, color) of a shape. What the editor draws over its picture stays over it.
        self.frames = [[shape[:4] for shape in shapes
                        if (shape[4] or shape[0] not in still) and not is_motion_sign(shape, fields)] for shapes, *_ in frames]

    def only(self, wanted):
        """The same recording with the shapes whose box is wanted."""
        part = copy(self)
        part.frames = [[shape for shape in shapes if wanted(shape[2])] for shapes in self.frames]
        return part

    def track(self):
        """The frames for the page: parts with the same shapes, and in them only the numbers that change."""
        parts, first = [], 0
        while first < len(self.frames):
            kinds = self._kinds(first)
            last = first
            while last < len(self.frames) and self._kinds(last) == kinds:
                last += 1
            shapes = [series([self.frames[frame][index][0] for frame in range(first, last)], first) for index in range(len(kinds))]
            parts.append({"i": first, "n": last - first, "s": shapes})
            first = last
        return {"fps": self.frame_rate, "t0": self.start, "n": len(self.frames), "defs": self._definitions(), "s": parts}

    def _kinds(self, frame):
        if not self.layout:
            return [(kind, color) for _, kind, _, color in self.frames[frame]]
        # Text on the left, such as the time, and text on the right, such as a value, are never the same shape.
        picture = self.layout.one("BitmapView")
        middle = picture.left + picture.width * .36
        return [(kind, box[0] < middle if kind == "text" else 0) for _, kind, box, _ in self.frames[frame]]

    def _definitions(self):
        return self.definitions("".join(shape[0] for shapes in self.frames for shape in shapes))

    def definitions(self, markup):
        """What the shapes refer to. A picture is there from the start, so that it is loaded once it shows."""
        writer = SvgWriter(self.runs, self.name)
        used_lines = set(re.findall(rf'href="#({self.name}r\d+_0)"', markup))
        lines = "".join(f'<g id="{name}">{line}</g>' for line, name in self.lines.items() if name in used_lines)
        glyphs = sorted(set(re.findall(rf'href="#{self.name}g(\d+_\d+)"', markup + lines)))
        used = set(re.findall(r"url\(#([^)]+)\)", markup))
        files = sorted(set(re.findall(rf'href="#{self.name}-([a-z-]+)"', markup)))
        return ("".join(f'<path id="{self.name}g{glyph}" d="{writer.outline(glyph)}"/>' for glyph in glyphs) + lines
                + "".join(f'<image id="{self.name}-{file}" href="/img/landing/ui/agent/{file}.webp" width="1" height="1" preserveAspectRatio="none"/>' for file in files)
                + "".join(f'<clipPath id="{name}">{clip}</clipPath>' for clip, name in self.clips.items() if name in used)
                + "".join(gradient.replace("@", name) for gradient, name in self.gradients.items() if name in used))


def picture_box(layout):
    """The picture of the preview, with room for the handles of a selection at its edge."""
    left, top, right, bottom = layout.one("BitmapView").box
    return left - 9, top - 9, right + 9, bottom + 9


def start_reader(runs_file, *options):
    # The text of all frames is in one file, which each process reads once.
    global reader
    reader = Runs(runs_file), *options


def read_frame(file):
    runs, prefix, picture, share_lines = reader
    writer, shapes = SvgWriter(runs, prefix, share_lines=share_lines), []
    for shape in Screen(file, runs).shapes:
        markup, box = writer.markup([shape]), shape["visible"]
        if markup:
            over = picture and box[0] >= picture[0] and box[1] >= picture[1] and box[2] <= picture[2] and box[3] <= picture[3]
            # The black ground under the picture is as large as the picture, and must not cover the video.
            is_ground = over and shape.get("fill") and not shape.get("stroke") and (box[2] - box[0]) > (picture[2] - picture[0]) * .95
            if is_ground:
                continue
            shapes.append((markup, shape["kind"], [round(value, 2) for value in box], color_of(shape), bool(over)))
    return shapes, dict(writer.clips), dict(writer.gradients), dict(writer.lines or {})


def keep_order(frames, still):
    """The shapes that never change and that nothing below them does either. The page draws them under all that moves."""
    while True:
        above = set()
        for shapes in {id(shapes): shapes for shapes in frames}.values():
            grounds = []
            for markup, kind, box, *_ in shapes:
                if markup not in still:
                    if kind != "text":
                        grounds.append(box)
                elif any(a[0] < box[2] and a[2] > box[0] and a[1] < box[3] and a[3] > box[1] for a in grounds):
                    above.add(markup)
                    grounds.append(box)
        if not above:
            return still
        still = still - above


def is_motion_sign(shape, fields):
    """The small curve beside a label stands where the label ends, which is elsewhere in every language. It stays in the still."""
    _, kind, box, *_ = shape
    if kind != "path" or abs(box[2] - box[0] - 13) > .6 or abs(box[3] - box[1] - 13) > .6:
        return False
    return any(field.contains(box) and box[2] < field.left + field.width * .82 for field in fields)


def series(markups, first):
    """One shape over some frames: [[first frame, frames, pieces of text, the numbers between them], ...]"""
    groups = []
    for index, markup in enumerate(markups):
        text = VALUE.sub(MARK, markup)
        if not groups or groups[-1][2] != text:
            groups.append([first + index, 0, text, []])
        groups[-1][1] += 1
        groups[-1][3].append(VALUE.findall(markup))
    for group in groups:
        pieces, changing = group[2].split(MARK), []
        texts = pieces[:1]
        for piece, values in zip(pieces[1:], zip(*group[3])):
            if len(set(values)) == 1:
                texts[-1] += values[0] + piece
                continue
            changing.append(["", *values] if "_" in values[0] else numbers([float(value) for value in values]))
            texts.append(piece)
        group[2:] = texts, changing
    return groups


def numbers(values):
    """[first, step] where they change evenly, or [count, *values]."""
    step = (values[-1] - values[0]) / (len(values) - 1)
    if all(abs(values[0] + step * index - value) < .06 for index, value in enumerate(values)):
        return [round(values[0], 3), round(step, 5)]
    return [len(values), *(int(value) if value == int(value) else value for value in values)]


class Translation:
    """Where a shape of the recording is on the screen in another language."""

    def __init__(self, source, target, strings):
        """strings: what the app writes in Japanese, and in the other language."""
        self.source, self.target = source, target
        self.limit = target.one("ElementPropertyTabView").bottom
        self.player, self.footer = source.one("PlayerView"), source.one(name="PART_Footer")
        there = target.fields()
        self.fields = []
        for label, field in source.fields().items():
            wanted = strings.get(label.rstrip("…"), label)
            match = there.get(wanted) or next((box for text, box in there.items()
                                               if text.endswith("…") and len(text) > 4 and wanted.startswith(text[:-1])), None)
            self.fields.append((field, match))
        # The tabs are half a pixel higher or lower with some fonts, and everything under them with them.
        self.down = target.one("ToolTabBar").top - source.one("ToolTabBar").top

    def field(self, box):
        x, y = (box[0] + box[2]) / 2, (box[1] + box[3]) / 2
        return next((pair for pair in self.fields if pair[0].holds(x, y)), None)

    def offset(self, box):
        """(right, down), or None when the field is not on the screen in this language."""
        pair = self.field(box)
        if pair:
            here, there = pair
            if there is None or there.bottom > self.limit:
                return None
            return round(there.right - here.right, 2), round(there.top - here.top, 2)
        if self.player.contains(box):
            # The picture is centred in the room that the tabs leave. The bar under it is fastened to the bottom.
            return 0, 0 if box[1] > self.footer.top - 12 else round(self.down / 2, 2)
        return 0, self.down


def translate(recording, translation, source_runs, target_runs, source_screen, target_screen):
    """The track of a recording, moved to a screen in another language."""
    track = recording.track()
    comma = find_comma(translation, source_runs, target_runs, source_screen, target_screen)
    glyphs = set()
    for part in track["s"]:
        kept = []
        for index, shape in enumerate(part["s"]):
            _, kind, box, _ = recording.frames[part["i"]][index]
            offset = translation.offset(box)
            if offset is None:
                continue
            for run in shape:
                if comma and kind == "text" and translation.field(box):
                    change = lambda text: re.sub(rf"(\d+)_{comma[0]}\b", lambda match: (glyphs.add(match[1]), f"{match[1]}_{comma[1]}")[1], text)
                    run[2] = [change(text) for text in run[2]]
                    run[3] = [[change(value) if isinstance(value, str) else value for value in values] for values in run[3]]
                if offset != (0, 0):
                    run[2][0] = f'<g transform="translate({text_of(offset[0])} {text_of(offset[1])})">' + run[2][0]
                    run[2][-1] += "</g>"
            kept.append(shape)
        part["s"] = kept
    writer = SvgWriter(target_runs)
    for face in sorted(glyphs):
        track["defs"] += f'<path id="{recording.name}g{face}_{comma[1]}" d="{writer.outline(comma[2])}"/>'
    return track


def find_comma(translation, source_runs, target_runs, source_screen, target_screen):
    """(glyph of the point, glyph of the comma, its key) if this language writes numbers with a comma."""
    def numbers_in(screen, field):
        # The value stands at the right of its field.
        return [shape["run"] for shape in screen.shapes if shape["kind"] == "text" and len(shape["run"]["glyphs"]) > 3
                and field.contains(shape["visible"]) and shape["visible"][0] >= field.left + field.width * .4]

    for here, there in translation.fields:
        if there is None:
            continue
        for a in numbers_in(source_screen, here):
            for b in numbers_in(target_screen, there):
                different = [(x, y) for x, y in zip(a["glyphs"], b["glyphs"]) if x != y]
                if len(a["glyphs"]) == len(b["glyphs"]) and len(different) == 1:
                    return *different[0], f"{b['face']}_{different[0][1]}"
    return None


def share_markup(track):
    """Each markup once, in "m". A shape that never changes is only its number there, and a run is [first frame, number, numbers between]."""
    known = {}
    number = lambda pieces: known.setdefault(tuple(pieces), len(known))
    for part in track["s"]:
        part["s"] = [number(runs[0][2]) if len(runs) == 1 and not runs[0][3] else [[first, number(pieces), values] for first, _, pieces, values in runs]
                     for runs in part["s"]]
    track["m"] = [list(pieces) for pieces in known]


def save_track(track, path):
    if "s" in track:
        share_markup(track)
    path.write_text(json.dumps(track, ensure_ascii=False, separators=(",", ":")))


