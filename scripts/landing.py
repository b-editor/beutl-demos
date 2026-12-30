#!/usr/bin/env python3
"""Make the films and the screens of the Beutl landing page again, in a beutl-web checkout.

  landing.py screens --web ../beutl-web                      the screens of Beutl in all languages
  landing.py screens --web ../beutl-web --languages ja de --only grading
  landing.py films --web ../beutl-web                        the films and their posters
  landing.py films --web ../beutl-web --only watch
  landing.py media                                           only fetch what the projects use
"""

import argparse
from pathlib import Path
import subprocess
import sys

from landing_tools import beutl, films, media, screens


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("media", help="fetch and prepare the footage, fonts and models")
    for name, text in (("screens", "capture Beutl's screens and convert them"), ("films", "render the films and encode them")):
        command = commands.add_parser(name, help=text)
        command.add_argument("--web", required=True, type=Path, help="a beutl-web checkout, whose files are replaced")
        command.add_argument("--only", nargs="+", default=[], metavar="NAME", help="only these, by the names in landing/*.json")
        command.add_argument("--revision", help="another full Beutl commit SHA than the one in landing/beutl.lock.json")
        command.add_argument("--source", help="fetch that commit from a local clone instead of GitHub")
        command.add_argument("--reuse", action="store_true", help="convert what was captured or rendered the last time")
    commands.choices["screens"].add_argument("--languages", nargs="+", default=list(beutl.CULTURES), choices=beutl.CULTURES, metavar="LANGUAGE")
    args = parser.parse_args()

    if args.command == "media":
        media.prepare_media()
        return
    if not (args.web / "apps/web/public").is_dir():
        raise ValueError("--web must name a beutl-web checkout.")
    if sys.platform != "darwin":
        raise RuntimeError("The footage is decoded with AVFoundation; run this on macOS.")
    media.prepare_media()
    checkout = beutl.prepare_checkout(args.revision, args.source)
    if args.command == "screens":
        if not args.reuse:
            films.prepare_sources(checkout, {screens.WANTED.get(name, {}).get("work") for name in args.only or screens.WANTED})
        screens.make_screens(args.web, args.languages, args.only, checkout, args.reuse)
    else:
        films.make_films(args.web, args.only, checkout, args.reuse)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, RuntimeError, LookupError, subprocess.CalledProcessError) as error:
        print(f"Error: {error}", file=sys.stderr)
        sys.exit(1)
