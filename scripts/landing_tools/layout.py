"""Where every control of a captured screen is, as CaptureWindow.cs wrote it."""

from dataclasses import dataclass
import json


@dataclass(frozen=True)
class Control:
    type: str
    name: str | None
    left: float
    top: float
    width: float
    height: float
    text: str | None
    # Names, or types of controls without a name, from the nearest parent outwards.
    parents: tuple

    @property
    def right(self):
        return self.left + self.width

    @property
    def bottom(self):
        return self.top + self.height

    @property
    def box(self):
        return self.left, self.top, self.right, self.bottom

    def contains(self, box, slack=1):
        return (box[0] >= self.left - slack and box[1] >= self.top - slack
                and box[2] <= self.right + slack and box[3] <= self.bottom + slack)

    def holds(self, x, y):
        return self.left <= x <= self.right and self.top <= y <= self.bottom


class Layout:
    def __init__(self, path):
        self.controls = [Control(item["type"], item["name"], *item["box"], item["text"], tuple(item["parents"]))
                         for item in json.loads(path.read_text())]

    def all(self, type=None, name=None, parent=None, within=None):
        """The controls that fit; parent is the nearest one, within a control that holds them on the screen."""
        return [control for control in self.controls
                if (type is None or control.type == type) and (name is None or control.name == name)
                and (parent is None or control.parents[:1] == (parent,)) and (within is None or within.contains(control.box))]

    def one(self, type=None, name=None, parent=None, within=None):
        found = self.all(type, name, parent, within)
        if not found:
            raise LookupError(f"The screen has no {type or ''} {name or ''}: Beutl has changed, and scripts/landing_tools has to follow.")
        return found[0]

    def fields(self):
        """The fields of the properties that are on the screen, by their label. A label that is cut off ends with …"""
        fields, end = {}, self.one("ElementPropertyTabView").bottom
        borders = [border for border in self.all(name="FieldBorder") if border.top < end]
        for label in self.all(name="PART_HeaderTextBlock"):
            border = next((border for border in borders if border.contains(label.box)), None)
            if border and label.text:
                fields.setdefault(label.text, border)
        return fields
