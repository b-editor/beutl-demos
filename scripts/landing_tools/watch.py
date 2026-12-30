"""Builds the pocket watch: the CC0 model by Poly Haven, taken apart, with an engine-turned dial and case back."""

import json
import shutil

import numpy as np
from PIL import Image, ImageFilter

# The model is a few centimetres in metres; in the scenes a unit is a tenth of a millimetre.
UNITS = 10000.0
TEXTURE = 6144
GOLD = np.array([.94, .70, .40], "f4")
DIAL_RADIUS, BACK_RADIUS = .0257, .0236


def build_watch(source, art, output):
    if (output / "back.gltf").exists():
        return
    Image.MAX_IMAGE_PIXELS = None
    model = Model(source / "pocket_watch_4k.gltf")
    gold_textures(source, output)
    dial_textures(art, output)
    back_textures(art, output)
    write_parts(model, output)
    print("Built the watch", flush=True)


class Model:
    """Reads the meshes of the glTF file."""

    def __init__(self, path):
        self.gltf = json.loads(path.read_text())
        self.data = (path.parent / self.gltf["buffers"][0]["uri"]).read_bytes()

    def accessor(self, index):
        accessor = self.gltf["accessors"][index]
        view = self.gltf["bufferViews"][accessor["bufferView"]]
        kind = {5126: "<f4", 5123: "<u2", 5125: "<u4"}[accessor["componentType"]]
        width = {"SCALAR": 1, "VEC2": 2, "VEC3": 3}[accessor["type"]]
        offset = view.get("byteOffset", 0) + accessor.get("byteOffset", 0)
        return np.frombuffer(self.data, kind, accessor["count"] * width, offset).reshape(-1, width)

    def part(self, node, primitive=0):
        """(positions, normals, texture coordinates, indices)"""
        node = self.gltf["nodes"][node]
        mesh = self.gltf["meshes"][node["mesh"]]["primitives"][primitive]
        attributes = mesh["attributes"]
        positions = self.accessor(attributes["POSITION"]).astype("f4") + np.array(node.get("translation", [0, 0, 0]), "f4")
        return (positions, self.accessor(attributes["NORMAL"]).astype("f4"),
                self.accessor(attributes["TEXCOORD_0"]).astype("f4"),
                self.accessor(mesh["indices"]).ravel().astype("u4"))


def write_parts(model, output):
    def textured(name, color, metal, normal):
        return {"name": name, "doubleSided": True, "normalTexture": {"index": 2},
                "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}, "metallicRoughnessTexture": {"index": 1}}}, [color, metal, normal]

    def plain(name, color, metallic, roughness, **more):
        return {"name": name, "pbrMetallicRoughness": {"baseColorFactor": color, "metallicFactor": metallic,
                                                       "roughnessFactor": roughness}, **more}, []

    write_gltf(output, "body", [model.part(node) for node in (1, 0, 3)],
               *textured("gold", "gold_d.jpg", "gold_mr.jpg", "gold_n.jpg"))
    write_gltf(output, "glass", [model.part(1, 1)], *plain("glass", [0, 0, 0, .015], 0, .02, alphaMode="BLEND"))

    blue = plain("blued steel", [.05, .12, .62, 1], 1, .22, doubleSided=True)
    for name, node in (("hour", 2), ("minute", 5), ("second", 4)):
        positions, normals, *rest = model.part(node)
        # Every hand points up, whatever time the model shows.
        tip = np.hypot(positions[:, 0], positions[:, 1]).argmax()
        angle = np.arctan2(positions[tip, 0], positions[tip, 1])
        turn = np.array([[np.cos(angle), -np.sin(angle), 0], [np.sin(angle), np.cos(angle), 0], [0, 0, 1]], "f4")
        positions, normals = positions @ turn.T, normals @ turn.T
        write_gltf(output, name, [(positions, normals, *rest)], *blue)
    # The small red hand that counts frames is a short copy of the second hand.
    positions = positions * np.array([.27 * 1.9, .27, .6], "f4")
    positions[:, 2] += .0040 - positions[:, 2].min()
    write_gltf(output, "frame", [(positions, normals, *rest)], *plain("red steel", [.86, .035, .02, 1], 0, .3, doubleSided=True))

    for name in ("dial", "dial2k"):
        write_gltf(output, name, [disc(DIAL_RADIUS, lambda radius: .00384)],
                   *textured("dial", f"{name}_d.jpg", f"{name}_mr.png", f"{name}_n.png"))

    # The case back follows the curve of the model's own.
    case = model.part(1)[0]
    radius = np.hypot(case[:, 0], case[:, 1])
    at = np.arange(0, .0262, .001)
    depth = np.array([case[(radius >= r - .0011) & (radius < r + .0011), 2].min() for r in at])
    curve = np.polyfit(np.concatenate([-at, at]), np.concatenate([depth, depth]), 6)
    write_gltf(output, "back", [disc(BACK_RADIUS, lambda r: float(np.polyval(curve, r)) - .00012, back=True)],
               *textured("back", "back_d.jpg", "back_mr.png", "back_n.png"))


def write_gltf(output, name, parts, material, images):
    data, views, accessors, primitives = b"", [], [], []

    def add(values, component, kind, target, bounds=False):
        nonlocal data
        raw = values.tobytes()
        views.append({"buffer": 0, "byteOffset": len(data), "byteLength": len(raw), "target": target})
        accessor = {"bufferView": len(views) - 1, "componentType": component, "count": len(values), "type": kind}
        if bounds:
            accessor |= {"min": values.min(0).tolist(), "max": values.max(0).tolist()}
        accessors.append(accessor)
        data += raw + b"\0" * (-len(raw) % 4)
        return len(accessors) - 1

    for positions, normals, coordinates, indices in parts:
        primitives.append({"material": 0, "indices": add(indices.astype("<u4").reshape(-1, 1), 5125, "SCALAR", 34963), "attributes": {
            "POSITION": add((positions * UNITS).astype("<f4"), 5126, "VEC3", 34962, bounds=True),
            "NORMAL": add(normals.astype("<f4"), 5126, "VEC3", 34962),
            "TEXCOORD_0": add(coordinates.astype("<f4"), 5126, "VEC2", 34962)}})
    (output / f"{name}.bin").write_bytes(data)
    (output / f"{name}.gltf").write_text(json.dumps({
        "asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"name": name, "mesh": 0}],
        "meshes": [{"name": name, "primitives": primitives}], "materials": [material],
        "textures": [{"source": index} for index in range(len(images))], "images": [{"uri": image} for image in images],
        "accessors": accessors, "bufferViews": views, "buffers": [{"byteLength": len(data), "uri": f"{name}.bin"}]}))


def disc(radius, height, rings=90, sides=180, back=False):
    positions, normals, coordinates, indices = [], [], [], []
    for ring in range(rings + 1):
        r = radius * ring / rings
        step = 1e-5
        slope = (height(r + step) - height(max(r - step, 0))) / (step + min(r, step))
        for side in range(sides + 1):
            angle = 2 * np.pi * side / sides
            x, y = r * np.cos(angle), r * np.sin(angle)
            normal = np.array([-slope * np.cos(angle), -slope * np.sin(angle), 1.0])
            normal /= np.linalg.norm(normal)
            positions.append((x, y, height(r)))
            normals.append(-normal if back else normal)
            coordinates.append((((-x if back else x) / radius + 1) / 2, (1 - y / radius) / 2))
    for ring in range(rings):
        for side in range(sides):
            a = ring * (sides + 1) + side
            b, c, d = a + 1, a + sides + 1, a + sides + 2
            indices += [a, b, d, a, d, c] if back else [a, d, b, a, c, d]
    return np.array(positions, "f4"), np.array(normals, "f4"), np.array(coordinates, "f4"), np.array(indices, "u4")


def gold_textures(source, output):
    """The case keeps its scratches and loses its brown stains."""
    color = read(source / "pocket_watch_diff_4k.jpg")
    light = np.clip((color.mean(-1, keepdims=True) - .10) / .52, 0, 1) ** .5
    save(GOLD * (.60 + .40 * light), output / "gold_d.jpg", quality=95)
    metal = read(source / "pocket_watch_arm_4k.jpg")
    save(np.stack([metal[..., 0], np.clip(metal[..., 1] * .55 + .03, .10, .6), np.ones(metal.shape[:2], "f4")], -1),
         output / "gold_mr.jpg", quality=95)
    shutil.copyfile(source / "pocket_watch_nor_gl_4k.jpg", output / "gold_n.jpg")


def dial_textures(art, output):
    """Hobnails in the middle of the dial and fine rings on the small one, where zone.webp says."""
    x, y = grid()
    zone = read(art / "zone.webp", size=TEXTURE)
    middle, small = zone[..., 0], zone[..., 1]
    diagonal, pitch = np.cos(np.pi / 4), .00082 / DIAL_RADIUS
    hobnails = np.minimum(1 - wave((x + y) * diagonal / pitch), 1 - wave((x - y) * diagonal / pitch))
    ring = 1 - wave(np.hypot(x, y + .0113 / DIAL_RADIUS) * DIAL_RADIUS / .00016)
    relief = hobnails * middle * pitch * TEXTURE / 2 * .26 - small * 3
    normal_map(relief + ring * small * .00016 * TEXTURE / (2 * DIAL_RADIUS) * .045, output / "dial_n.png")
    grain = np.random.default_rng(3).random((TEXTURE, TEXTURE), dtype="f4") * .05
    metal = np.stack([np.ones_like(middle), np.clip(.34 + grain - .02 * middle, 0, 1), np.clip(middle + small * .9, 0, 1)], -1)
    save(metal, output / "dial_mr.png")
    Image.open(art / "dial.webp").convert("RGB").save(output / "dial_d.jpg", quality=96, subsampling=0)

    # The whole watch is seen from afar, where the fine rings would only flicker.
    normal_map(relief, output / "dial_far.png")
    for full, half in (("dial_d.jpg", "dial2k_d.jpg"), ("dial_mr.png", "dial2k_mr.png"), ("dial_far.png", "dial2k_n.png")):
        Image.open(output / full).resize((2048, 2048), Image.LANCZOS).save(output / half)
    (output / "dial_far.png").unlink()


def back_textures(art, output):
    """Barleycorn: rings that wander in and out, each one half a lobe further round."""
    x, y = grid()
    mark = Image.open(art / "mark.webp").convert("L").resize((TEXTURE, TEXTURE)).filter(ImageFilter.GaussianBlur(3))
    mark = np.asarray(mark, "f4") / 255
    radius, angle, pitch = np.hypot(x, y), np.arctan2(y, x), .0215
    lobes = .0105 * np.sin(angle * 48) * np.clip(radius * 1.6, 0, 1)
    side = np.where(np.floor((radius + lobes) / pitch) % 2 > 0, 1, -1)
    rings = 1 - wave((radius + side * lobes) / pitch)
    fan = np.cos(angle * 24 + np.sin(radius * 26) * 1.1) * .5 + .5
    field = np.clip((radius - .225) / .012, 0, 1) * np.clip((.775 - radius) / .012, 0, 1)
    normal_map(field * (rings * pitch * TEXTURE / 2 * .20 * (.65 + .35 * fan)) - mark * 15, output / "back_n.png")
    grain = np.random.default_rng(5).random((TEXTURE, TEXTURE), dtype="f4") * .04
    save(np.stack([1 - .55 * mark, .20 + grain + .28 * mark, np.ones_like(mark)], -1), output / "back_mr.png")
    save(GOLD * (1 - .62 * mark[..., None]), output / "back_d.jpg", quality=96)


def grid():
    line = (np.arange(TEXTURE, dtype="f4") + .5) / TEXTURE * 2 - 1
    return np.meshgrid(line, -line)


def wave(x):
    """A triangle wave between 0 and 1."""
    return 2 * np.abs(x - np.floor(x + .5))


def normal_map(height, path):
    down, right = np.gradient(height.astype("f4"))
    length = 1 / np.sqrt(right * right + down * down + 1)
    vectors = np.stack([-right * length, down * length, length], -1) * .5 + .5
    Image.fromarray((np.clip(vectors, 0, 1) * 255 + .5).astype("u1")).save(path, compress_level=1)


def read(path, size=None):
    image = Image.open(path).convert("RGB")
    return np.asarray(image.resize((size, size)) if size else image, "f4") / 255


def save(values, path, **options):
    options = options or {"compress_level": 1}
    Image.fromarray((np.clip(values, 0, 1) * 255).astype("u1")).save(path, **options)
