"""Writes shapes as small SVG: each glyph, gradient and clip once, and pictures as WebP."""

import base64
import hashlib
import io
import math
import re

from PIL import Image, ImageCms

from .svg_read import (IDENTITY, as_round_rect, bounds, intersect, is_straight, move, move_box, move_path, multiply, read_color,
                       read_matrix)


def text_of(value):
    """At most two decimals: a fiftieth of a pixel does not show."""
    text = f"{value:.2f}".rstrip("0").rstrip(".")
    return "0" if text in ("-0", "") else text


def short_id(text):
    return hashlib.md5(text.encode(), usedforsecurity=False).hexdigest()[:7]


def letter_id(text):
    """Without digits, which tracks.py would take for a number that changes."""
    return short_id(text).translate(str.maketrans("0123456789", "ghijklmnop"))


class SvgWriter:
    def __init__(self, runs, prefix="", density=2, share_lines=False):
        """density: the pixels of a picture per pixel of the app. share_lines: a line of text is written once, however often it is used."""
        self.runs, self.prefix, self.density = runs, prefix, density
        self.lines = {} if share_lines else None
        self.glyphs, self.gradients, self.clips, self.pictures = {}, {}, {}, {}
        self.body = []

    # Output

    def add(self, shape):
        element = self._element(shape)
        if element:
            self.body.append((tuple(self._clip_ids(shape)), element))

    def markup(self, shapes=None):
        """The elements added so far, or the given shapes on their own."""
        if shapes is not None:
            kept, self.body = self.body, []
            for shape in shapes:
                self.add(shape)
            markup, self.body = self.markup(), kept
            return markup
        parts, current = [], ()
        for clips, element in self.body:
            if clips != current:
                parts.append("</g>" * len(current))
                parts += [f'<g clip-path="url(#{clip})">' for clip in clips]
                current = clips
            parts.append(element)
        return "".join(parts) + "</g>" * len(current)

    def definitions(self):
        return ("".join(f'<path id="{name}" d="{self.outline(key)}"/>' for key, name in self.glyphs.items())
                + "".join(gradient.replace("@", name) for gradient, name in self.gradients.items())
                + "".join(f'<clipPath id="{name}">{clip}</clipPath>' for clip, name in self.clips.items()))

    def document(self, view):
        body = self.markup()
        return (f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{" ".join(map(text_of, view))}" width="{text_of(view[2])}" '
                f'height="{text_of(view[3])}"><defs>{self.definitions()}</defs>{body}</svg>')

    def outline(self, glyph):
        """The outline in whole thousandths of the text size, which is a fiftieth of a pixel at 20 px."""
        return re.sub(r"-?\d*\.?\d+", lambda number: str(round(float(number[0]))), self.runs.glyphs[glyph]).replace(" -", "-")

    # Shapes

    def _element(self, shape):
        kind = shape["kind"]
        if kind == "text":
            return self._text(shape)
        if kind == "image":
            return self._image(shape)
        if kind == "file":
            opacity = f' opacity="{text_of(shape["alpha"])}"' if shape["alpha"] < .995 else ""
            left, top, right, bottom = shape["box"]
            return (f'<use href="#{self.prefix}-{shape["file"]}"{opacity} transform="translate({text_of(left)} {text_of(top)})'
                    f'scale({text_of(right - left)} {text_of(bottom - top)})"/>')
        style, matrix, transform = self._style(shape), shape["matrix"], ""
        uneven = abs(matrix[0] - matrix[3]) > 1e-6 or (shape.get("stroke") and abs(matrix[0] - 1) > 1e-6)
        if not is_straight(matrix) or uneven:
            transform = f' transform="matrix({" ".join(f"{value:.5g}" for value in matrix)})"'
            matrix = IDENTITY
        if kind == "rect":
            box, radius = move_box(matrix, shape["own_box"]), shape["radius"] * matrix[0]
            if shape["cut"] and not radius and not shape.get("stroke") and not transform:
                box = intersect(box, shape["cut"])
                shape["cut"] = None
            corner = f' rx="{text_of(radius)}"' if radius else ""
            return f"<rect{self._place(box)}{corner}{style}{transform}/>"
        if kind == "ellipse":
            left, top, right, bottom = move_box(matrix, shape["own_box"])
            return (f'<ellipse cx="{text_of((left + right) / 2)}" cy="{text_of((top + bottom) / 2)}" '
                    f'rx="{text_of((right - left) / 2)}" ry="{text_of((bottom - top) / 2)}"{style}{transform}/>')
        if (circle := as_circle(shape["path"])) and not transform:
            x, y = move(matrix, *circle[:2])
            return f'<circle cx="{text_of(x)}" cy="{text_of(y)}" r="{text_of(circle[2] * matrix[0])}"{style}/>'
        rule = ' fill-rule="evenodd"' if shape["rule"] == "evenodd" and len(shape["path"]) > 1 else ""
        return f'<path d="{path_data(shape["path"], matrix)}"{rule}{style}{transform}/>'

    @staticmethod
    def _place(box):
        return (f' x="{text_of(box[0])}" y="{text_of(box[1])}" width="{text_of(box[2] - box[0])}" '
                f'height="{text_of(box[3] - box[1])}"')

    def _style(self, shape):
        style, fill = "", shape["fill"]
        if fill is None:
            style += ' fill="none"'
        elif fill != "#000000":
            style += f' fill="{self._paint(shape, fill)}"'
        if fill and shape["fill_opacity"] < .999:
            style += ' fill-opacity="{}"'.format(f"{shape['fill_opacity']:.3f}".rstrip("0"))
        if shape.get("stroke"):
            style += f' stroke="{self._paint(shape, shape["stroke"])}" stroke-width="{text_of(shape["stroke_width"])}"'
            if shape["stroke_opacity"] < .995:
                style += f' stroke-opacity="{text_of(shape["stroke_opacity"])}"'
            for key, name in (("cap", "linecap"), ("join", "linejoin"), ("dash", "dasharray")):
                if shape[key]:
                    style += f' stroke-{name}="{shape[key]}"'
        return style

    def _paint(self, shape, color):
        if not color.startswith("url"):
            return color
        source = shape["gradients"][color[5:-1]]
        matrix = multiply(shape["matrix"], read_matrix(source.get("gradientTransform")))
        stops = "".join(
            f'<stop offset="{text_of(float(stop.get("offset")))}" stop-color="{read_color(stop.get("stop-color"))}"'
            + (f' stop-opacity="{text_of(float(stop.get("stop-opacity")))}"' if stop.get("stop-opacity") else "") + "/>" for stop in source)
        if source.tag.endswith("linearGradient"):
            x1, y1 = move(matrix, float(source.get("x1")), float(source.get("y1")))
            x2, y2 = move(matrix, float(source.get("x2")), float(source.get("y2")))
            gradient = (f'<linearGradient id="@" gradientUnits="userSpaceOnUse" x1="{text_of(x1)}" y1="{text_of(y1)}" '
                        f'x2="{text_of(x2)}" y2="{text_of(y2)}">{stops}</linearGradient>')
        else:
            gradient = (f'<radialGradient id="@" gradientUnits="userSpaceOnUse" cx="{source.get("cx")}" cy="{source.get("cy")}" '
                        f'r="{source.get("r")}" gradientTransform="matrix({" ".join(f"{value:.5g}" for value in matrix)})">{stops}</radialGradient>')
        return f"url(#{self.gradients.setdefault(gradient, self.prefix + 'p' + letter_id(gradient))})"

    def _text(self, shape):
        run, matrix = shape["run"], shape["matrix"]
        scale, glyphs = run["size"] / 1000, []
        for index, (glyph, x, y) in enumerate(zip(run["glyphs"], run["at"][::2], run["at"][1::2])):
            key = f"{run['face']}_{glyph}"
            if not self.runs.glyphs[key]:
                continue
            name = self.glyphs.setdefault(key, f"{self.prefix}g{key}")
            x, y = x / scale, y / scale
            glyphs.append(f'<use href="#{name}"' + (f' x="{x:.0f}"' if abs(x) > .5 else "") + (f' y="{y:.0f}"' if abs(y) > .5 else "") + "/>")
        if not glyphs:
            return ""
        if self.lines is not None:
            line = "".join(glyphs)
            name = f"{self.prefix}r{int(short_id(line), 16)}_0"
            self.lines[line] = name
            glyphs = [f'<use href="#{name}"/>']
        if is_straight(matrix):
            baseline = matrix[3] * run["y"] + matrix[5]
            if matrix[3] == 1:
                baseline = round(baseline * 2) / 2
            transform = (f"translate({text_of(matrix[0] * run['x'] + matrix[4])} {text_of(baseline)})"
                         f"scale({f'{matrix[0] * scale:.4f}'.rstrip('0')})")
        else:
            values = multiply(matrix, (scale, 0, 0, scale, run["x"], run["y"]))
            transform = "matrix(" + " ".join(f"{value:.4f}".rstrip("0").rstrip(".") for value in values) + ")"
        opacity = f' fill-opacity="{text_of(run["alpha"])}"' if run["alpha"] < .995 else ""
        return f'<g fill="{run["color"]}"{self._weight(run)}{opacity} transform="{transform}">{"".join(glyphs)}</g>'

    def _weight(self, run):
        """The app draws light text on a dark ground a little heavier than its outline."""
        color, size = run["color"], run["size"]
        light = (int(color[1:3], 16) * .3 + int(color[3:5], 16) * .59 + int(color[5:7], 16) * .11) / 255
        weight = 20 if str(run["face"]) in self.runs.color_fonts else 9 if light < .3 else 14 if light < .72 else 18
        width = weight * 16 / size if size < 26 else 0
        return f' stroke="{color}" stroke-width="{width:.0f}"' if width >= 1 else ""

    def _image(self, shape):
        data, matrix, box = self._webp(shape), shape["matrix"], shape["box"]
        opacity = f' opacity="{text_of(shape["opacity"])}"' if shape["opacity"] < .995 else ""
        if is_straight(matrix):
            return f'<image href="{data}"{self._place(box)} preserveAspectRatio="none"{opacity}/>'
        width, height = shape["size"]
        return (f'<image href="{data}" width="{text_of(width)}" height="{text_of(height)}" '
                f'transform="matrix({" ".join(f"{value:.4g}" for value in matrix)})" preserveAspectRatio="none"{opacity}/>')

    def _webp(self, shape):
        key = short_id(shape["data"]) + str(len(shape["data"]))
        if key not in self.pictures:
            image, box = read_picture(shape), shape["box"]
            width, height = round((box[2] - box[0]) * self.density), round((box[3] - box[1]) * self.density)
            if width < image.width or height < image.height:
                image = image.resize((max(1, min(width, image.width)), max(1, min(height, image.height))), Image.LANCZOS)
            if image.mode == "RGBA" and image.getextrema()[3][0] == 255:
                image = image.convert("RGB")
            file = io.BytesIO()
            image.save(file, "WEBP", quality=82, method=6)
            self.pictures[key] = "data:image/webp;base64," + base64.b64encode(file.getvalue()).decode()
        return self.pictures[key]

    def _clip_ids(self, shape):
        outlines = []
        if shape["cut"]:
            outlines.append(f"<rect{self._place(shape['cut'])}/>")
        for clip in shape["clips"]:
            if clip["kind"] == "path":
                outlines.append(f'<path d="{path_data(clip["path"], clip["matrix"])}"/>')
            elif clip["kind"] == "rect":
                outlines.append(f'<rect{self._place(clip["box"])} rx="{text_of(clip["radius"] * clip["matrix"][0])}"/>')
        return [self.clips.setdefault(outline, self.prefix + "c" + letter_id(outline)) for outline in outlines]


def read_picture(shape):
    """The preview comes with a color profile of its own; the page shows sRGB."""
    image = Image.open(io.BytesIO(base64.b64decode(shape["data"].split(",", 1)[1])))
    profile = image.info.get("icc_profile")
    if not profile:
        return image
    alpha = image.getchannel("A") if image.mode == "RGBA" else None
    result = ImageCms.profileToProfile(image.convert("RGB"), ImageCms.ImageCmsProfile(io.BytesIO(profile)),
                                       ImageCms.createProfile("sRGB"), outputMode="RGB")
    if alpha is not None and alpha.getextrema()[0] < 255:
        result.putalpha(alpha)
    return result


def as_circle(path):
    """(x, y, radius) of a path that is one, which Skia draws with dozens of curves."""
    if len(path) != 1:
        return None
    ends = [points[-1] for command, points in path[0] if points]
    if len(ends) < 16 or any(command not in "MQZ" for command, _ in path[0]):
        return None
    left, top, right, bottom = bounds(ends)
    x, y, radius = (left + right) / 2, (top + bottom) / 2, (right - left) / 2
    return (x, y, radius) if all(abs(math.hypot(px - x, py - y) - radius) < .06 for px, py in ends) else None


def path_data(path, matrix):
    parts = []
    for subpath in path:
        moved = move_path(matrix, subpath)
        rect = as_round_rect(moved) if is_straight(matrix) else None
        parts.append(round_rect_data(rect) if rect else "".join(
            command + " ".join(text_of(value) for point in points for value in point) for command, points in moved))
    return "".join(parts)


def round_rect_data(rect):
    left, top, right, bottom, (a, b, c, d) = rect
    arc = lambda radius, x, y: f"a{text_of(radius)} {text_of(radius)} 0 0 1 {text_of(x)} {text_of(y)}" if radius else ""
    return (f"M{text_of(left + a)} {text_of(top)}H{text_of(right - b)}{arc(b, b, b)}V{text_of(bottom - c)}{arc(c, -c, c)}"
            f"H{text_of(left + d)}{arc(d, -d, -d)}V{text_of(top + a)}{arc(a, a, -a)}Z")
