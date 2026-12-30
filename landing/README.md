# Landing-page films and screens

The films on [beutl.beditor.net](https://beutl.beditor.net) and the screens of Beutl over
them come from the projects in `works/`. After a change to Beutl's UI, one command makes
the screens again in all 13 languages:

```bash
python3 -m pip install -r landing/requirements.txt
python3 scripts/landing.py screens --web /path/to/beutl-web
```

And after a change to a project, this renders the films and encodes them:

```bash
python3 scripts/landing.py films --web /path/to/beutl-web
```

The screens take about 40 minutes and the films 15, without any input. The first run
of `screens` takes longer, because it also renders the films that the reel is cut from. Both
replace the files in the beutl-web checkout and commit nothing. Look at the pages
before you commit them there. Open a project of `works/` in Beutl to edit it; run
`scripts/landing.py media` first, which fetches the footage it uses.

## What it needs

- macOS: the footage is decoded with AVFoundation, and a GPU renders the 3D scenes.
- FFmpeg with `libx264`, `libsvtav1` and `libopus`, and FFprobe, on `PATH`.
- Python 3.10 or later with the packages above, and Git.
- The .NET SDK named by the pinned Beutl's `global.json`. If
  [cslive](https://github.com/yuto-trd/cslive) is installed, it runs Beutl without a build.
- About 5 GB for the footage, the checkout of Beutl and the captures. The first run
  downloads them into `landing/media` and `.cache/landing`.

## Useful options

```bash
# Some languages or some screens. The names are in screens.json.
python3 scripts/landing.py screens --web ../beutl-web --languages ja de --only grading audio

# One film. The names are in films.json; "map" is the data of the cherry blossom map.
python3 scripts/landing.py films --web ../beutl-web --only watch

# Another Beutl commit, before it goes into beutl.lock.json.
python3 scripts/landing.py screens --web ../beutl-web --revision <full commit SHA>

# Only convert or encode again what the last run captured or rendered.
python3 scripts/landing.py screens --web ../beutl-web --reuse
```

## Update Beutl

1. Put the new commit into `beutl.lock.json`.
2. Run `screens`. If a control has another name or place, the command says which one it
   does not find. The rules are in `scripts/landing_tools/parts.py`, by the types and names
   of Beutl's controls. `harness/` uses the app itself, and says which member is gone.
3. Look at every language. The names of elements in the projects are translated in
   `names/<language>.json`; the rest of the text is Beutl's own.

## How it works

`harness/` is a small program in Beutl's own solution. It opens a project in the real
editor without a window, draws the window as SVG with the same calls as on the screen, and
writes where every control is. `scripts/landing_tools` makes small files of that:

| File | Responsibility |
| --- | --- |
| `screens.json` | Each screen: the project, the selected element, the time, the panels and what happens on it |
| `agent.json` | What the agent and the person say to each other, and what the elements are called |
| `films.json` | Each film: the project, its size on the page, quality and poster |
| `media.json` | Where the footage, fonts and the model of the watch come from |
| `scripts/landing_tools/svg_read.py`, `svg_write.py` | Skia's SVG as a flat list of shapes, and back as small files |
| `scripts/landing_tools/parts.py` | Take the editor apart into the pieces that fly in on the page |
| `scripts/landing_tools/tracks.py` | What moves on a screen, for each frame |
| `harness/Motions.cs` | Using a panel as a person would: scrolling, dragging, choosing |
| `harness/AgentFilm.cs`, `AgentSession.cs` | The session with the agent |
| `harness/NodeGraphScreen.cs` | The node graph, and the pictures on its nodes |
| `scripts/landing_tools/watch.py` | Build the pocket watch and its engraving |
| `scripts/landing_tools/films.py` | Render, encode, and make the posters and the map |

A playing editor is recorded once, in Japanese. In the other languages the same values
change in other places, so the recording is moved to where the fields are.

The session with the agent uses the real agent tab and Beutl's own tools, but no model and
no account: the edits come from [`assets/agent-session.json`](../assets/agent-session.json),
and the texts from `agent.json`. It runs once in each language for the screen, and once for
what the preview shows, which is a film on the page.

In the pinned Beutl a Preview node only shows the last shader pass before the output of the
graph ([beutl#6609](https://github.com/b-editor/beutl/issues/6609)). `NodeGraphScreen.cs`
connects one plate after the other to the output to take their pictures. When Beutl is
updated to a version with a fix, `ForEachPreviewAsync` can go.

`works/*-cropped` are the same films with the text nearer to the middle, for the reel at the
top of the page, which is cropped on some windows.

## Sources and licenses

The footage is not in this repository. `media.json` has its addresses, and every user
fetches it from there under the terms of its owner.

- **Launch:** NASA, [media usage guidelines](https://www.nasa.gov/nasa-brand-center/images-and-media/).
- **Mountain, dance, silhouettes and Tokyo:** [Mixkit](https://mixkit.co/license/), Stock Video Free License.
- **Pocket watch:** [Poly Haven](https://polyhaven.com/a/pocket_watch), CC0. The dial, hands and case back are changed.
- **Fonts:** Zen Old Mincho, Zen Kaku Gothic New and Dela Gothic One, SIL Open Font License, from Google Fonts.
- **`art/blossom.webp`:** made from flowering dates of the Japan Meteorological Agency
  (出典: 気象庁ホームページ「さくらの開花日」を加工して作成), elevation from
  [Terrain Tiles](https://registry.opendata.aws/terrain-tiles/) (SRTM and GMTED2010 courtesy
  of the U.S. Geological Survey, ETOPO1 courtesy of NOAA), and NASA Black Marble.
- **The rest of `art/`:** the music was synthesized in code, and the other pictures were drawn in code.
