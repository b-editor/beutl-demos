"""Takes the screen of the editor apart, so that the page can put it together again.

Each control becomes a group of one SVG. What is left belongs to the panels: their grounds, and the lines, scroll bars
and accents on them.
"""

import json

from PIL import Image, ImageChops

from .svg_read import Screen, color_of
from .svg_write import SvgWriter, read_picture

# The short names that the page uses for the panels.
PANELS = {"pre": "PlayerView", "lib": "LibraryTabView", "tl": "TimelineTabView", "pr": "ElementPropertyTabView"}
GROUND = "#0e0e0f"
# The page shows each step of the drag but the second, which has not moved the lettering yet.
SKIPPED_STEP = 1


class Piece:
    def __init__(self, panel, kind, box):
        self.panel, self.kind, self.box, self.shapes = panel, kind, box, []

    @property
    def area(self):
        return (self.box[2] - self.box[0]) * (self.box[3] - self.box[1])


def find_areas(layout):
    """The boxes of the four panels. Each reaches to the middle of the gap beside it."""
    controls = {name: next(control for control in layout.all("ToolControl") if control.contains(layout.one(view).box))
                for name, view in PANELS.items()}
    window = layout.one("EditView")
    left = (controls["lib"].right + controls["pre"].left) / 2
    right = (controls["pre"].right + controls["pr"].left) / 2
    # A whole pixel, so that the edges of the grounds stay sharp.
    middle = int((controls["pre"].bottom + controls["tl"].top) / 2 - .5)
    return {"pre": (left, 0, right, middle), "lib": (0, 0, left, middle),
            "tl": (0, middle, window.width, window.height), "pr": (right, 0, window.width, middle)}


def find_pieces(layout, areas):
    pieces = []

    def add(panel, kind, controls, grow=(0, 0, 0, 0)):
        area = areas[panel]
        for control in controls:
            box = (max(control.left - grow[0], area[0]), max(control.top - grow[1], area[1]),
                   min(control.right + grow[2], area[2]), min(control.bottom + grow[3], area[3] - 1))
            if box[2] - box[0] > 4 and box[3] - box[1] > 4:
                pieces.append(Piece(panel, kind, box))

    def inside(panel):
        area = areas[panel]
        return lambda control: area[0] <= control.left < area[2] and area[1] <= control.top < area[3]

    for panel in PANELS:
        add(panel, "tab", filter(inside(panel), layout.all("ToolTabStripItem")), (0, 0, 1, 0))
        add(panel, "tab", filter(inside(panel), layout.all("ToolTabBar")))
    # The bar that marks the active tool stands left of its button.
    add("pre", "", layout.all("PreviewToolButton"), (3, 0, 0, 0))
    add("pre", "", [control for control in layout.all() if control.parents[:2] == ("StackPanel", "InnerRightPresenter")
                    and control.type in ("Button", "ToggleButton")], (0, 0, 2, 0))
    add("pre", "", layout.all("PlayerSeekBar"), (4, 3, 4, 0))
    add("pre", "", layout.all(name="PART_TimePanel"), (4, 2, 4, 5))
    add("pre", "", [control for control in layout.all(parent="PART_TransportPanel")
                    if control.type in ("Button", "RepeatButton", "ToggleButton")], (0, 0, 0, 1))
    add("pre", "", [control for control in layout.all() if control.parents[:2] == ("StackPanel", "PART_FooterRightPresenter")
                    and control.type in ("Button", "ComboBox")], (0, 0, 0, 1))
    add("lib", "tab", layout.all("Border", "Tabs"))
    add("lib", "tab", filter(inside("lib"), layout.all("Panel", parent="LibrarySectionView")))
    add("lib", "card", filter(inside("lib"), layout.all("LibraryEntryControl")))
    add("tl", "ruler", layout.all("Border", "RulerBar"))
    add("tl", "lh", filter(inside("tl"), layout.all("LayerHeader")))
    add("tl", "el", [control for control in layout.all("Border", "border") if "TimelinePanel" in control.parents and inside("tl")(control)],
        (0, .5, 0, .5))
    add("pr", "tab", layout.all("ElementHeadView"))
    # The buttons that align an element are rows of their own kind, which come as one piece.
    icons = layout.all("PropertyFieldsPanel", "icons")
    add("pr", "row", [row for row in layout.all("PropertyLinkRow") if inside("pr")(row) and not any(panel.contains(row.box) for panel in icons)])
    add("pr", "tab", filter(inside("pr"), layout.all(name="header")))
    add("pr", "tab", filter(inside("pr"), icons), (0, 3, 0, 3))
    add("pr", "row", filter(inside("pr"), layout.all("ObjectRowHost")))
    return pieces


class EditorParts:
    def __init__(self, svg, runs, layout, moving, size_label):
        """moving: the boxes of the shapes that the track of the playing editor draws instead. size_label: the field that is dragged."""
        self.layout, self.runs = layout, runs
        self.screen = Screen(svg, runs)
        self.areas = find_areas(layout)
        self.pieces = find_pieces(layout, self.areas)
        self.picture = layout.one("BitmapView").box
        self.field = layout.fields()[size_label]
        self.moving = {id(shape) for shape in find_shapes(self.screen.shapes, moving)}
        self.grounds = {panel: [] for panel in PANELS}
        self.accents = {panel: [] for panel in PANELS}
        self.selection, self.playhead = [], []
        self._sort_shapes()

    def _over_picture(self, box):
        left, top, right, bottom = self.picture
        return left - 4 <= box[0] and box[2] <= right + 4 and top - 4 <= box[1] and box[3] <= bottom + 4

    def _sort_shapes(self):
        seen_picture = False
        rows_top = self.layout.one("Border", "RulerBar").top
        for shape in self.screen.shapes:
            box = shape["visible"]
            x, y = (box[0] + box[2]) / 2, (box[1] + box[3]) / 2
            if shape["kind"] == "image" and abs(box[0] - self.picture[0]) < 3 and box[2] - box[0] > self.field.width * 3:
                seen_picture = True
                continue
            if self._over_picture(box):
                # What lies under the picture is never seen.
                if seen_picture:
                    self.selection.append(shape)
                continue
            panel = next((name for name, area in self.areas.items() if area[0] <= x <= area[2] and area[1] <= y <= area[3]), "pre")
            color = shape.get("stroke") or shape.get("fill")
            if panel == "tl" and shape["kind"] != "text" and color == "#2563eb" and y > rows_top and box[2] - box[0] < 14:
                self.playhead.append(shape)
                continue
            piece = self._piece_for(shape, box, x, y)
            if piece:
                piece.shapes.append(shape)
            elif is_accent(color):
                self.accents[panel].append(shape)
            else:
                self.grounds[panel].append(shape)

    def _piece_for(self, shape, box, x, y):
        width, height = box[2] - box[0], box[3] - box[1]
        found = None
        for piece in self.pieces:
            left, top, right, bottom = piece.box
            slack = 4.5 if piece.kind in ("el", "") else 1.2
            if (left - slack <= box[0] and box[2] <= right + slack and top - 1.6 <= box[1] and box[3] <= bottom + 1.6
                    and left <= x <= right and top <= y <= bottom and (found is None or piece.area < found.area)):
                found = piece
        if found is None or shape["kind"] in ("text", "image"):
            return found
        # The lines and boxes of the panels themselves are as wide as the piece on them.
        if width > found.box[2] - found.box[0] - .6 and height < 1.6:
            return None
        is_wide = width >= self.layout.one("LibraryTabView").width - 7
        return None if shape["kind"] == "rect" and is_wide and found.kind == "tab" and not saturation(shape["fill"]) else found

    def write(self, svg, info, drag=None):
        """The groups as one SVG, and as JSON where they belong. drag: the captures of the size being dragged."""
        writer = SvgWriter(self.runs, "k", density=2.2)
        groups = []
        for panel, area in self.areas.items():
            ground = (f'<rect x="{area[0]:g}" y="{area[1]:g}" width="{area[2] - area[0]:g}" height="{area[3] - area[1]:g}" fill="{GROUND}"/>'
                      + writer.markup(self.grounds[panel]))
            groups += [group(f"kb-{panel}", ground), group(f"kl-{panel}", writer.markup(self.accents[panel]))]
        size = None
        for index, piece in enumerate(self.pieces):
            groups.append(group(f"kp{index}", writer.markup([shape for shape in piece.shapes if id(shape) not in self.moving])))
            changing = [shape for shape in piece.shapes if id(shape) in self.moving]
            if changing:
                groups.append(group(f"kd{index}", writer.markup(changing)))
            if piece.kind == "row" and piece.box[0] <= self.field.left < piece.box[2] and piece.box[1] <= self.field.top < piece.box[3]:
                size = index
        groups += [group("k-hand", writer.markup(self.selection)), group("k-head", writer.markup(self.playhead))]
        definitions = writer.definitions()
        meta = {"p": [[piece.panel, *box_and_size(piece.box), piece.kind] for piece in self.pieces],
                "field": box_and_size((self.field.left - 2, self.field.top - 2, self.field.right + 2, self.field.bottom + 2)), "size": size}
        if drag:
            step_definitions, steps = drag.groups(self)
            definitions += step_definitions
            groups += steps
            meta["moon"] = drag.lettering_box(self.picture)
        svg.write_text(f'<svg xmlns="http://www.w3.org/2000/svg" width="0" height="0" aria-hidden="true"><defs>{definitions}{"".join(groups)}</defs></svg>')
        info.write_text(json.dumps(meta, separators=(",", ":")))


class Drag:
    """The captures while the pointer drags the size: the picture, the selection on it and the field at each step."""

    def __init__(self, folder, runs):
        self.runs = runs
        files = sorted(folder.glob("[0-9]*.svg"))
        self.steps = [Screen(file, runs).shapes for index, file in enumerate(files) if index != SKIPPED_STEP]

    def groups(self, parts):
        writer, groups = SvgWriter(self.runs, "d"), []
        field = parts.field
        for index, shapes in enumerate(self.steps):
            after = next(at for at, shape in enumerate(shapes) if is_preview(shape, parts.picture)) + 1
            groups.append(group(f"kh{index}", writer.markup([shape for shape in shapes[after:] if parts._over_picture(shape["visible"])])))
            groups.append(group(f"kf{index}", writer.markup([shape for shape in shapes if field.contains(shape["visible"], slack=2)])))
        return writer.definitions(), groups

    def picture_at(self, step, picture):
        return read_picture(next(shape for shape in self.steps[step] if is_preview(shape, picture))).convert("RGB")

    def _lettering(self, picture):
        """The part of the picture that the size changes, in its pixels."""
        change = ImageChops.difference(self.picture_at(0, picture), self.picture_at(-1, picture)).convert("L")
        # The light on the rest of the lettering changes a little too, which does not show.
        left, top, right, bottom = change.point(lambda value: 255 * (value > 48)).getbbox()
        return left - 14, top - 14, right + 14, bottom + 14

    def lettering_box(self, picture):
        width = self.picture_at(0, picture).width
        scale = (picture[2] - picture[0]) / width
        left, top, right, bottom = self._lettering(picture)
        return [round(value, 3) for value in (picture[0] + left * scale, picture[1] + top * scale, (right - left) * scale, (bottom - top) * scale)]

    def save_pictures(self, picture, lettering, still):
        """The lettering at every step in one picture of 5 by 4, and the whole picture before the drag."""
        frames, box = [self.picture_at(step, picture) for step in range(len(self.steps))], self._lettering(picture)
        # Two pixels per pixel of the app.
        scale = 2 * (picture[2] - picture[0]) / frames[0].width
        width, height = round((box[2] - box[0]) * scale), round((box[3] - box[1]) * scale)
        sheet = Image.new("RGB", (width * 5, height * 4))
        for index in range(20):
            frame = frames[min(index, len(frames) - 1)].crop(box).resize((width, height), Image.LANCZOS)
            sheet.paste(frame, (index % 5 * width, index // 5 * height))
        sheet.save(lettering, quality=86, method=6)
        frames[0].resize((1600, 900), Image.LANCZOS).save(still, quality=88, method=6)


def is_preview(shape, picture):
    box = shape["visible"]
    return shape["kind"] == "image" and box[2] - box[0] > (picture[2] - picture[0]) * .9


def find_shapes(shapes, wanted):
    """The shape nearest to each (kind, box, color), when it is about as large and in about the same place."""
    found = []
    for kind, box, color in wanted:
        best = None
        for shape in shapes:
            visible = shape["visible"]
            # Text is as wide as what it says at that moment.
            slack = 9 if kind == "text" else 1.8
            if (shape["kind"] != kind or color_of(shape) != color or any(shape is other for other in found)
                    or abs((visible[2] - visible[0]) - (box[2] - box[0])) > slack or abs((visible[3] - visible[1]) - (box[3] - box[1])) > 1.8):
                continue
            distance = abs(visible[0] + visible[2] - box[0] - box[2]) + abs(visible[1] + visible[3] - box[1] - box[3])
            if distance < (12 if kind == "text" else 6) and (best is None or distance < best[0]):
                best = distance, shape
        if best is None:
            raise LookupError(f"A {kind} at {box} moves while the editor plays, but is not on its screen.")
        found.append(best[1])
    return found


def is_accent(color):
    """Lines and marks that are brighter than a panel."""
    if not color or color.startswith("url"):
        return False
    return saturation(color) > 14 or int(color[1:3], 16) > 90


def saturation(color):
    if not color or color.startswith("url"):
        return 0
    channels = [int(color[at:at + 2], 16) for at in (1, 3, 5)]
    return max(channels) - min(channels)


def group(name, markup):
    return f'<g id="{name}">{markup}</g>'


def box_and_size(box):
    values = [round(value, 2) for value in (box[0], box[1], box[2] - box[0], box[3] - box[1])]
    return [int(value) if value == int(value) else value for value in values]
