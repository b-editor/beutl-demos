"""Reads a screen that the app drew as SVG into a flat list of shapes, in the app's own pixels.

Skia writes one group per clip and per transform. Here every shape has its place on the screen and only the clips that
cut something off. A shape is a dict with these keys:

  kind      rect, ellipse, path, image, file (a picture that the page has) or text
  box       where it is: left, top, right, bottom
  visible   the part of the box that no clip hides
  matrix    from its own coordinates to the screen
  cut       the rectangle that cuts it, or None
  clips     the other clips that cut it
"""

import base64
import io
import json
import math
import re
import xml.etree.ElementTree as ET

from fontTools.pens.svgPathPen import SVGPathPen
from fontTools.pens.transformPen import TransformPen
from fontTools.ttLib import TTFont

SVG = "{http://www.w3.org/2000/svg}"
HREF = "{http://www.w3.org/1999/xlink}href"
IDENTITY = (1, 0, 0, 1, 0, 0)
NAMED_COLORS = {
    "black": "#000000", "white": "#ffffff", "navy": "#000080", "blue": "#0000ff", "green": "#008000", "teal": "#008080",
    "lime": "#00ff00", "aqua": "#00ffff", "maroon": "#800000", "purple": "#800080", "olive": "#808000", "gray": "#808080",
    "silver": "#c0c0c0", "red": "#ff0000", "fuchsia": "#ff00ff", "yellow": "#ffff00"}


def read_color(text):
    text = NAMED_COLORS.get(text, text).lower()
    return "#" + "".join(digit * 2 for digit in text[1:]) if len(text) == 4 else text


# Geometry

def multiply(a, b):
    return (a[0] * b[0] + a[2] * b[1], a[1] * b[0] + a[3] * b[1], a[0] * b[2] + a[2] * b[3],
            a[1] * b[2] + a[3] * b[3], a[0] * b[4] + a[2] * b[5] + a[4], a[1] * b[4] + a[3] * b[5] + a[5])


def is_straight(matrix):
    """Neither turned nor slanted."""
    return matrix[1] == matrix[2] == 0


def move(matrix, x, y):
    return matrix[0] * x + matrix[2] * y + matrix[4], matrix[1] * x + matrix[3] * y + matrix[5]


def move_box(matrix, box):
    points = [move(matrix, x, y) for x in (box[0], box[2]) for y in (box[1], box[3])]
    return bounds(points)


def bounds(points):
    return (min(x for x, _ in points), min(y for _, y in points), max(x for x, _ in points), max(y for _, y in points))


def intersect(a, b):
    return max(a[0], b[0]), max(a[1], b[1]), min(a[2], b[2]), min(a[3], b[3])


def is_inside(inner, outer, slack=.02):
    return (inner[0] >= outer[0] - slack and inner[1] >= outer[1] - slack
            and inner[2] <= outer[2] + slack and inner[3] <= outer[3] + slack)


def read_matrix(text):
    matrix = IDENTITY
    for name, values in re.findall(r"(\w+)\(([^)]*)\)", text or ""):
        values = [float(value) for value in re.split(r"[ ,]+", values.strip())]
        if name == "translate":
            step = (1, 0, 0, 1, values[0], values[1] if len(values) > 1 else 0)
        elif name == "scale":
            step = (values[0], 0, 0, values[1] if len(values) > 1 else values[0], 0, 0)
        elif name == "rotate":
            cos, sin = math.cos(math.radians(values[0])), math.sin(math.radians(values[0]))
            step = (cos, sin, -sin, cos, 0, 0)
            if len(values) > 1:
                step = multiply(multiply((1, 0, 0, 1, values[1], values[2]), step), (1, 0, 0, 1, -values[1], -values[2]))
        else:
            step = tuple(values)
        matrix = multiply(matrix, step)
    return matrix


def read_path(data):
    """The subpaths, each a list of (command, points). Skia writes only absolute M, L, Q, C and Z."""
    subpaths = []
    for command, numbers in re.findall(r"([A-Za-z])([^A-Za-z]*(?:e-?\d+[^A-Za-z]*)*)", data):
        numbers = [float(number) for number in re.findall(r"-?\d*\.?\d+(?:e-?\d+)?", numbers)]
        points = list(zip(numbers[::2], numbers[1::2]))
        if command == "M":
            subpaths.append([("M", points[:1])] + [("L", [point]) for point in points[1:]])
        elif command == "Z":
            subpaths[-1].append(("Z", []))
        else:
            size = {"L": 1, "Q": 2, "C": 3}[command]
            subpaths[-1] += [(command, points[at:at + size]) for at in range(0, len(points), size)]
    return subpaths


def move_path(matrix, subpath):
    return [(command, [move(matrix, *point) for point in points]) for command, points in subpath]


def as_round_rect(subpath):
    """(left, top, right, bottom, corner radii) of a subpath that is a rectangle, or None."""
    points = [point for _, group in subpath for point in group]
    ends = [group[-1] for _, group in subpath if group]
    if len(points) < 4 or any(command == "C" for command, _ in subpath):
        return None
    # It is closed, straight only along the axes, and curved only where it turns.
    if math.hypot(ends[0][0] - ends[-1][0], ends[0][1] - ends[-1][1]) > .02:
        return None
    at, curves = ends[0], 0
    for command, group in subpath[1:]:
        if command == "L" and min(abs(group[0][0] - at[0]), abs(group[0][1] - at[1])) > 1e-3:
            return None
        curves += command == "Q"
        if group:
            at = group[-1]
    left, top, right, bottom = bounds(points)
    if right - left < .01 or bottom - top < .01:
        return None
    upper = [x for x, y in ends if abs(y - top) < 2e-4]
    lower = [x for x, y in ends if abs(y - bottom) < 2e-4]
    if len(upper) < 2 or len(lower) < 2:
        return None
    radii = [min(upper) - left, right - max(upper), right - max(lower), min(lower) - left]
    radii = [0 if radius < .03 else radius for radius in radii]
    if any(radii) and curves < 4 * sum(radius > 0 for radius in radii):
        return None
    centers = [(left + radii[0], top + radii[0]), (right - radii[1], top + radii[1]),
               (right - radii[2], bottom - radii[2]), (left + radii[3], bottom - radii[3])]
    for x, y in ends:
        fits = min(abs(x - left), abs(x - right), abs(y - top), abs(y - bottom)) < .02
        for (cx, cy), radius, side, half in zip(centers, radii, (-1, 1, 1, -1), (-1, -1, 1, 1)):
            if radius and (x - cx) * side > .02 and (y - cy) * half > .02:
                fits = abs(math.hypot(x - cx, y - cy) - radius) < .06
        if not fits:
            return None
    return left, top, right, bottom, radii


# The file

class Runs:
    """The text of one or more screens: runs of glyphs, and the outlines of the glyphs in thousandths of the text size."""

    def __init__(self, path):
        data = json.loads(path.read_text())
        self.runs, self.glyphs, self.files = data["runs"], data["glyphs"], data.get("pictures", [])
        self.color_fonts = set(data["fonts"])
        self._read_color_fonts(data["fonts"])

    def _read_color_fonts(self, fonts):
        """The icons are in a font with colors, for which Skia gives no outlines."""
        for face, content in fonts.items():
            font = TTFont(io.BytesIO(base64.b64decode(content)))
            order, shapes, scale = font.getGlyphOrder(), font.getGlyphSet(), 1000 / font["head"].unitsPerEm
            layers = getattr(font["COLR"], "ColorLayers", {}) if "COLR" in font else {}
            for index in {glyph for run in self.runs if str(run["face"]) == face for glyph in run["glyphs"]}:
                if self.glyphs.get(f"{face}_{index}"):
                    continue
                pen = SVGPathPen(shapes, lambda value: str(round(value)))
                flipped = TransformPen(pen, (scale, 0, 0, -scale, 0, 0))
                for name in [layer.name for layer in layers.get(order[index], [])] or [order[index]]:
                    shapes[name].draw(flipped)
                self.glyphs[f"{face}_{index}"] = pen.getCommands()


class Screen:
    def __init__(self, svg, runs):
        root = ET.parse(svg).getroot()
        self.width, self.height = float(root.get("width")), float(root.get("height"))
        self._runs, self._files = runs.runs, runs.files
        self._definitions, self._images = {}, {}
        for element in root.iter():
            name = element.tag.removeprefix(SVG)
            if name == "clipPath":
                self._definitions[element.get("id")] = element[0] if len(element) else None
            elif name == "image":
                self._images[element.get("id")] = element
            elif name in ("linearGradient", "radialGradient"):
                self._definitions[element.get("id")] = element
        self.shapes = []
        self._walk(root, IDENTITY, (0, 0, self.width, self.height), [])

    def _walk(self, parent, matrix, limit, clips):
        for element in parent:
            name = element.tag.removeprefix(SVG)
            if name in ("clipPath", "defs", "linearGradient", "radialGradient"):
                continue
            if name == "g":
                inner = multiply(matrix, read_matrix(element.get("transform")))
                clip = re.match(r"url\(#(.+)\)", element.get("clip-path") or "")
                if not clip:
                    self._walk(element, inner, limit, clips)
                elif (outline := self._outline(self._definitions.get(clip[1]), inner)) is not None:
                    rectangular = is_rectangle(outline)
                    self._walk(element, inner, intersect(limit, outline["box"]), clips if rectangular else [*clips, outline])
                continue
            shape = self._image(element, matrix) if name == "use" else self._shape(element, matrix)
            if shape is None:
                continue
            half = shape.get("stroke_width", 0) / 2
            box = shape["box"]
            box = (box[0] - half, box[1] - half, box[2] + half, box[3] + half)
            visible = intersect(box, limit)
            if visible[2] - visible[0] > .001 and visible[3] - visible[1] > .001:
                shape |= {"visible": visible, "cut": None if is_inside(box, limit) else limit,
                          "clips": [clip for clip in clips if not contains(clip, box)]}
                self.shapes.append(shape)

    def _outline(self, element, matrix):
        """What a shape element encloses: kind, box, matrix, and its geometry."""
        if element is None:
            return None
        matrix = multiply(matrix, read_matrix(element.get("transform")))
        number = lambda key: float(element.get(key, 0))
        kind = element.tag.removeprefix(SVG)
        if kind == "rect":
            box = (number("x"), number("y"), number("x") + number("width"), number("y") + number("height"))
            return {"kind": kind, "matrix": matrix, "own_box": box, "radius": number("rx"), "box": move_box(matrix, box)}
        if kind == "ellipse":
            box = (number("cx") - number("rx"), number("cy") - number("ry"), number("cx") + number("rx"), number("cy") + number("ry"))
            return {"kind": kind, "matrix": matrix, "own_box": box, "box": move_box(matrix, box)}
        if kind == "path":
            path = read_path(element.get("d", ""))
            points = [point for subpath in path for _, group in subpath for point in group]
            return {"kind": kind, "matrix": matrix, "path": path, "box": move_box(matrix, bounds(points))} if points else None
        raise ValueError(f"Unknown shape: {kind}")

    def _shape(self, element, matrix):
        shape = self._outline(element, matrix)
        if shape is None:
            return None
        fill, stroke = element.get("fill") or "#000000", element.get("stroke")
        paint = lambda text: text if text.startswith("url") else read_color(text)
        shape |= {"fill": None if fill == "none" else paint(fill), "fill_opacity": float(element.get("fill-opacity") or 1),
                  "rule": element.get("fill-rule"), "gradients": self._definitions}
        if stroke and stroke != "none":
            shape |= {"stroke": paint(stroke), "stroke_width": float(element.get("stroke-width") or 1),
                      "stroke_opacity": float(element.get("stroke-opacity") or 1), "cap": element.get("stroke-linecap"),
                      "join": element.get("stroke-linejoin"), "dash": element.get("stroke-dasharray")}
        return self._text(shape) or shape

    def _text(self, shape):
        """SvgExport.cs left a box in the place of each run of glyphs and of some pictures, with their number as its color."""
        if shape["kind"] != "rect" or not (shape["fill"] or "").startswith("#0"):
            return None
        color = int(shape["fill"][1:], 16)
        if 0 < color - 0x0a0000 <= len(self._files):
            return {"kind": "file", "box": shape["box"], "matrix": shape["matrix"], **self._files[color - 0x0a0001]}
        number = color - 0x0b0000
        if not 0 < number <= len(self._runs):
            return None
        run, box = self._runs[number - 1], shape["own_box"]
        if abs(box[2] - box[0] - max(run["box"][0], .1)) > .05 or abs(box[3] - box[1] - max(run["box"][1], .1)) > .05:
            return None
        return {"kind": "text", "box": shape["box"], "matrix": shape["matrix"], "run": run}

    def _image(self, element, matrix):
        image = self._images[element.get(HREF)[1:]]
        matrix = multiply(matrix, read_matrix(element.get("transform")))
        size = float(image.get("width")), float(image.get("height"))
        return {"kind": "image", "matrix": matrix, "size": size, "box": move_box(matrix, (0, 0, *size)), "data": image.get(HREF),
                "opacity": float(element.get("fill-opacity") or element.get("opacity") or 1)}


def color_of(shape):
    if shape["kind"] == "text":
        return shape["run"]["color"]
    if shape["kind"] == "file":
        return shape["file"]
    color = shape.get("stroke") or shape.get("fill")
    # A gradient has another name in every file.
    return "gradient" if color and color.startswith("url") else color


def is_rectangle(outline):
    """Whether a clip is only a rectangle along the axes, which the visible box already says."""
    if not is_straight(outline["matrix"]):
        return False
    if outline["kind"] == "rect":
        return not outline["radius"]
    if outline["kind"] == "path" and len(outline["path"]) == 1:
        rect = as_round_rect(outline["path"][0])
        return rect is not None and not any(rect[4])
    return False


def contains(clip, box):
    """Whether a clip with round corners leaves the whole box."""
    rect = None
    if is_straight(clip["matrix"]):
        if clip["kind"] == "rect":
            rect = (*clip["box"], [clip["radius"] * clip["matrix"][0]] * 4)
        elif clip["kind"] == "path" and len(clip["path"]) == 1:
            rect = as_round_rect(move_path(clip["matrix"], clip["path"][0]))
    if rect is None:
        return False
    left, top, right, bottom, radii = rect
    radius = max(radii)
    inset = radius * .3
    if is_inside(box, (left + inset, top + inset, right - inset, bottom - inset)):
        return True
    return is_inside(box, (left, top, right, bottom)) and (
        box[0] >= left + radius and box[2] <= right - radius or box[1] >= top + radius and box[3] <= bottom - radius)
