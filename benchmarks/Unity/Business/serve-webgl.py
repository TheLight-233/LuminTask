"""Serve a built WebGL player with Unity's gzip headers on localhost."""

import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


class PlayerHandler(SimpleHTTPRequestHandler):
    def guess_type(self, path):
        if path.endswith(".gz"):
            return super().guess_type(path[:-3])
        return super().guess_type(path)

    def end_headers(self):
        path = Path(self.translate_path(self.path))
        if path.suffix == ".gz" and path.is_file():
            self.send_header("Content-Encoding", "gzip")
        super().end_headers()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("player", type=Path, help="Directory containing the player's index.html")
    parser.add_argument("--port", type=int, default=8000)
    args = parser.parse_args()
    if not (args.player / "index.html").is_file():
        parser.error("player must contain index.html")
    handler = partial(PlayerHandler, directory=args.player.resolve())
    with ThreadingHTTPServer(("127.0.0.1", args.port), handler) as server:
        print(f"Player at http://127.0.0.1:{args.port}/", flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
