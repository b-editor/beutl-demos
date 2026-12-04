#!/usr/bin/env python3
"""Reproduce the Beutl demo recordings in an isolated app checkout."""

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PROJECT = "tests/Beutl.HeadlessUITests/Beutl.HeadlessUITests.csproj"
SCENARIO = "Beutl.HeadlessUITests.Demos.HeroDemoCaptureTests."
AGENT_TEST = "Beutl.HeadlessUITests.Demos.AgentDemoCaptureTests.Record_agent_workflow"
WEB_ASSET_LIMIT = 25 * 1024 * 1024


def run(args, *, cwd=None, env=None, capture=False):
    args = [str(arg) for arg in args]
    if not capture:
        print("+ " + " ".join(args), flush=True)
    return subprocess.run(args, cwd=cwd, env=env, check=True, text=True,
                          stdout=subprocess.PIPE if capture else None).stdout


def prepare(args):
    lock = json.loads((ROOT / "beutl.lock.json").read_text())
    revision = args.revision or lock["revision"]
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Use a full Beutl commit SHA, not a moving branch or tag.")
    checkout = ROOT / ".cache" / ("beutl-" + revision)
    if not checkout.exists():
        checkout.parent.mkdir(parents=True, exist_ok=True)
        # Publish a complete checkout only after fetching the exact revision succeeds.
        with tempfile.TemporaryDirectory(dir=checkout.parent, prefix="prepare-") as temporary:
            run(["git", "init", temporary])
            run(["git", "remote", "add", "origin", lock["repository"]], cwd=temporary)
            fetch_from = str(Path(args.source).resolve()) if args.source else "origin"
            run(["git", "fetch", "--depth=1", fetch_from, revision], cwd=temporary)
            run(["git", "checkout", "--detach", revision], cwd=temporary)
            Path(temporary).rename(checkout)
    if run(["git", "rev-parse", "HEAD"], cwd=checkout, capture=True).strip() != revision:
        raise RuntimeError(f"Unexpected revision in managed checkout: {checkout}")
    run(["git", "submodule", "update", "--init", "--recursive"], cwd=checkout)
    for patch in sorted((ROOT / "patches").glob("*.patch")):
        applied = subprocess.run(["git", "apply", "--reverse", "--check", str(patch)],
                                 cwd=checkout, capture_output=True)
        if applied.returncode == 0:
            continue
        run(["git", "apply", "--check", patch], cwd=checkout)
        run(["git", "apply", patch], cwd=checkout)
    # This directory is generated from src; edit the source here, not the managed copy.
    target = checkout / "tests/Beutl.HeadlessUITests/Demos"
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(ROOT / "src", target)
    assets = checkout / "tests/Beutl.HeadlessUITests/Assets/Demos"
    assets.mkdir(parents=True, exist_ok=True)
    shutil.copy2(ROOT / "assets/hero-editorial.json", assets)
    shutil.copy2(ROOT / "assets/fonts/Inter_28pt-Black.ttf", assets)
    return checkout


def run_scenario(args):
    checkout = prepare(args)
    command = args.command
    # The pinned revision decides the .NET version (net10.0 before 2.0.0-preview.12, net11.0 after).
    framework = re.search(r"<TargetFrameworks?>([^;<]+)",
                          (checkout / PROJECT).read_text()).group(1).strip()
    env = os.environ.copy()
    env.update(BEUTL_DEMO_CULTURE="en-US", BEUTL_REQUIRE_GPU="1",
               BEUTL_DEMO_STILLS_ONLY="1" if command == "preview" else "0",
               BEUTL_DEMO_CAPTURE_ONLY="0",
               BEUTL_DEMO_OUTPUT_DIR=str(Path(args.output).resolve()),
               BEUTL_DEMO_CAMERA_SETTINGS=str(Path(args.settings).resolve()))
    env["BEUTL_DEMO_ASSETS"] = str(ROOT / "assets")
    if command in {"check", "record", "preview", "agent"}:
        if sys.platform != "darwin":
            raise RuntimeError("The macOS presentation uses native AppKit cursors; run it on macOS.")
        cursor_dir = ROOT / ".cache/macos-cursors"
        run(["swift", "-module-cache-path", ROOT / ".cache/swift-modules",
             ROOT / "scripts/export-macos-cursors.swift", cursor_dir])
        env["BEUTL_DEMO_CURSOR_DIR"] = str(cursor_dir)
    if command in {"camera", "verify"}:
        if not args.capture:
            raise ValueError(f"{command} requires --capture /path/to/hero-capture-directory")
        env["BEUTL_DEMO_SOURCE_DIR"] = str(Path(args.capture).resolve())
    if command == "agent":
        env["BEUTL_DEMO_STILLS_ONLY"] = "1" if args.stills else "0"
        env["BEUTL_DEMO_DIRTY_REGIONS"] = "1"
        # The agent tab starts this as its MCP server, as the app does; the test project builds it.
        env["BEUTL_DEMO_DOTNET"] = str(Path(shutil.which("dotnet")).resolve())
        env["BEUTL_DEMO_MCP"] = str(checkout / "src/Beutl.AgentToolkit.Mcp/bin/Release" / framework / "Beutl.AgentToolkit.Mcp.dll")
        claude = shutil.which("claude")
        if not claude:
            raise RuntimeError("The agent scenario runs the installed Claude Code; `claude` is not on PATH.")
        binary = Path(claude).resolve()
        with open(binary, "rb") as file:
            if file.read(2) == b"#!":
                raise RuntimeError("The agent scenario starts Claude Code with an empty environment, where its npm script "
                                   "finds no Node.js. Install Claude Code with its native installer.")
        env["BEUTL_DEMO_CLAUDE"] = str(binary)
        env["BEUTL_DEMO_CLAUDE_VERSION"] = run([claude, "--version"], capture=True).split()[0]
    methods = {
        "record": "Record_hero_editorial_workflow", "preview": "Record_hero_editorial_workflow",
        "camera": "Render_camera_from_recording", "verify": "Verify_saved_hero_composition",
    }
    selection = ("FullyQualifiedName~Demos.DemoCameraMotionTests|"
                 "FullyQualifiedName~Demos.DemoCursorOverlayTests|"
                 "FullyQualifiedName~Demos.DemoGraphFramingTests|"
                 "FullyQualifiedName~GraphEditorInteractionTests.Fit_all_|"
                 "FullyQualifiedName~GraphEditorInteractionTests.Ruler_zoom_at_the_time_scale_limit_does_not_pan|"
                 "FullyQualifiedName~Demos.DemoFrameComposerTests|"
                 "FullyQualifiedName~Demos.DemoAgentOverlayTests") if command == "check" else (
                     "FullyQualifiedName=" + (AGENT_TEST if command == "agent" else SCENARIO + methods[command]))
    invocation = ["dotnet", "test", PROJECT, "-c", "Release", "-f", framework,
                  "--filter", selection, "--logger", "console;verbosity=normal"]
    if args.no_build:
        invocation += ["--no-build", "--no-restore"]
    run(invocation, cwd=checkout, env=env)
    if command == "agent" and not args.stills:
        assemble_agent(max(Path(args.output).resolve().glob("agent-*/"), key=lambda path: path.name))


def assemble_agent(capture):
    """Follow the recorded walkthrough with the finished teaser and end card, which carry the only audio."""
    ffmpeg = os.environ.get("BEUTL_DEMO_FFMPEG", "ffmpeg")
    editor = capture / "editor-demo-camera.mp4"
    delay = round(float(probe(editor)["format"]["duration"]) * 1000)
    output = capture / "agent-demo.mp4"
    run([ffmpeg, "-hide_banner", "-v", "error", "-xerror", "-y", "-i", editor, "-i", capture / "agent-finale.mp4",
         "-i", capture / "teaser-beat.wav", "-filter_complex",
         f"[0:v][1:v]concat=n=2:v=1:a=0[v];[2:a]adelay={delay}:all=1,apad[a]",
         "-map", "[v]", "-map", "[a]", "-shortest", "-c:v", "libx264", "-preset", "slow", "-crf", "20",
         "-pix_fmt", "yuv420p", "-colorspace", "bt709", "-color_trc", "bt709", "-color_primaries", "bt709",
         "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output])
    print(f"Finished: {output}", flush=True)


def probe(path):
    return json.loads(run(["ffprobe", "-v", "error", "-show_entries",
                           "stream=codec_name,width,height,r_frame_rate,nb_frames:format=duration,size",
                           "-of", "json", path], capture=True))


def web_assets(args):
    source = Path(args.video).resolve()
    media = probe(source)
    stream = media["streams"][0]
    if (stream["codec_name"], stream["width"], stream["height"], stream["r_frame_rate"]) != (
            "h264", 1920, 1080, "30/1"):
        raise ValueError("Expected the approved H.264 1920x1080, 30 fps camera recording.")
    if not 60 <= float(media["format"]["duration"]) <= 120:
        raise ValueError("Expected a one- to two-minute LP recording.")
    destination = Path(args.web).resolve() / "apps/web/public/img"
    if not destination.is_dir():
        raise ValueError("--web must name a beutl-web checkout.")
    ffmpeg = os.environ.get("BEUTL_DEMO_FFMPEG", "ffmpeg")

    def encode_within_limit(output, codec_options, quality_levels):
        for quality in quality_levels:
            run([ffmpeg, "-hide_banner", "-v", "error", "-xerror", "-y", "-i", source,
                 "-map", "0:v:0", "-an", "-fps_mode", "passthrough", *codec_options,
                 "-crf", str(quality), "-pix_fmt", "yuv420p", output])
            size = output.stat().st_size
            print(f"{output.name}: CRF {quality}, {size / (1024 * 1024):.2f} MiB", flush=True)
            if size <= WEB_ASSET_LIMIT:
                return
        raise RuntimeError(f"{output.name} exceeds the 25 MiB limit at the supported quality settings.")

    with tempfile.TemporaryDirectory(dir=destination, prefix=".showcase-") as temporary:
        work = Path(temporary)
        if source.stat().st_size <= WEB_ASSET_LIMIT:
            shutil.copy2(source, work / "showcase.mp4")
        else:
            encode_within_limit(work / "showcase.mp4",
                                ["-c:v", "libx264", "-preset", "slow", "-movflags", "+faststart"],
                                [20, 22])
        encode_within_limit(work / "showcase.webm",
                            ["-c:v", "libvpx-vp9", "-b:v", "0", "-deadline", "good",
                             "-cpu-used", "4", "-row-mt", "1", "-threads", "8"], [32, 34, 36])
        run([ffmpeg, "-hide_banner", "-v", "error", "-xerror", "-i", work / "showcase.mp4",
             "-frames:v", "1", "-update", "1", work / "showcase-poster.png"])
        for name in ["showcase.mp4", "showcase.webm"]:
            encoded = probe(work / name)
            video = encoded["streams"][0]
            if (video["width"], video["height"], video["r_frame_rate"]) != (1920, 1080, "30/1"):
                raise RuntimeError(f"{name} dimensions or frame rate changed during encoding.")
            if abs(float(encoded["format"]["duration"]) - float(media["format"]["duration"])) > 1 / 30:
                raise RuntimeError(f"{name} timing changed during encoding.")
            if (work / name).stat().st_size > WEB_ASSET_LIMIT:
                raise RuntimeError(f"{name} exceeds the 25 MiB static-asset limit.")
            run([ffmpeg, "-hide_banner", "-v", "error", "-xerror", "-i", work / name,
                 "-map", "0:v:0", "-an", "-f", "null", "-"])
        for name in ["showcase.mp4", "showcase.webm", "showcase-poster.png"]:
            (work / name).replace(destination / name)
            print(f"Updated {destination / name}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for command in ["prepare", "check", "preview", "record", "camera", "verify", "agent"]:
        sub = commands.add_parser(command)
        sub.add_argument("--source", help="Fetch the pinned revision from a local Beutl clone instead of GitHub")
        sub.add_argument("--revision", help="Try another full Beutl commit SHA in a separate managed checkout")
        sub.add_argument("--no-build", action="store_true", help="Use an already-built managed checkout")
        sub.add_argument("--settings", default=str(ROOT / "config/camera.json"))
        sub.add_argument("--output", default=str(ROOT / "captures"))
        sub.add_argument("--capture", help="Existing capture directory for camera/verify")
        if command == "agent":
            sub.add_argument("--stills", action="store_true", help="Replay the whole workflow but only save its checkpoints")
    web = commands.add_parser("web-assets")
    web.add_argument("--video", required=True)
    web.add_argument("--web", required=True)
    args = parser.parse_args()
    if args.command == "prepare":
        print(prepare(args))
    elif args.command == "web-assets":
        web_assets(args)
    else:
        run_scenario(args)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError, subprocess.CalledProcessError) as error:
        print(f"Error: {error}", file=sys.stderr)
        sys.exit(1)
