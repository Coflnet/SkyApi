"""Approve SkyCofl access in a browser, then run a local stdio MCP server."""

import argparse
import base64
import hashlib
from http.client import HTTPException
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from queue import Empty, SimpleQueue
import re
import secrets
import subprocess
import sys
from threading import Thread
from urllib.parse import parse_qs, urlencode
from urllib.request import HTTPRedirectHandler, Request, build_opener


ORIGIN = "https://sky.coflnet.com"
CLIENT_ID = "skycofl-local"
CALLBACK_PATH = "/oauth/callback"
TOKEN_ENV = "SKYCOFL_ACCESS_TOKEN"
LOGIN_TIMEOUT = 180


class Callback(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        message = b"Invalid SkyCofl callback."
        result = None
        path, _, query = self.path.partition("?")
        if path == CALLBACK_PATH and self.headers.get("Host") == self.server.callback_host:
            params = parse_qs(query, keep_blank_values=True)
            states = params.get("state", [])
            if len(states) == 1 and secrets.compare_digest(states[0].encode(), self.server.state):
                codes = params.get("code", [])
                errors = params.get("error", [])
                if not errors and len(codes) == 1 and re.fullmatch(r"[A-Za-z0-9_-]{43}", codes[0]):
                    result = (codes[0], None)
                    message = b"SkyCofl approval received. You can close this tab."
                elif not codes and len(errors) == 1:
                    error = "SkyCofl login canceled." if errors == ["access_denied"] else "SkyCofl login failed."
                    result = (None, error)
                    message = b"SkyCofl authorization ended. You can close this tab."
        try:
            self.send_response(200 if result else 400)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.send_header("Cache-Control", "no-store")
            self.send_header("Referrer-Policy", "no-referrer")
            self.end_headers()
            self.wfile.write(message)
        except OSError:
            pass
        finally:
            if result is not None:
                self.server.results.put(result)


def watch_browser(browser, results):
    if browser.wait():
        results.put((None, "Could not open a browser for SkyCofl login."))


def authorize(verifier, scope, env):
    state = secrets.token_urlsafe(32)
    challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).decode().rstrip("=")
    with ThreadingHTTPServer(("127.0.0.1", 0), Callback) as server:
        server.callback_host = f"127.0.0.1:{server.server_port}"
        server.state = state.encode()
        server.results = SimpleQueue()
        redirect = f"http://{server.callback_host}{CALLBACK_PATH}"
        query = urlencode({
            "response_type": "code",
            "client_id": CLIENT_ID,
            "redirect_uri": redirect,
            "scope": scope,
            "state": state,
            "code_challenge": challenge,
            "code_challenge_method": "S256",
        })
        # Isolate browser output from the MCP server's stdio transport.
        browser = subprocess.Popen(
            [sys.executable, "-c", "import sys, webbrowser; sys.exit(not webbrowser.open(sys.argv[1]))",
             f"{ORIGIN}/oauth/authorize?{query}"],
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env,
        )
        print("Approve SkyCofl access in your browser.", file=sys.stderr)
        Thread(target=watch_browser, args=(browser, server.results), daemon=True).start()
        Thread(target=server.serve_forever, daemon=True).start()
        try:
            code, error = server.results.get(timeout=LOGIN_TIMEOUT)
        except Empty:
            raise RuntimeError("SkyCofl login timed out.") from None
        finally:
            server.shutdown()
        if error:
            raise RuntimeError(error)
        return code, redirect


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *_):
        return None


def exchange(code, redirect, verifier):
    data = urlencode({
        "grant_type": "authorization_code",
        "client_id": CLIENT_ID,
        "redirect_uri": redirect,
        "code": code,
        "code_verifier": verifier,
    }).encode()
    request = Request(f"{ORIGIN}/api/oauth/token", data=data, headers={
        "Accept": "application/json",
        "Content-Type": "application/x-www-form-urlencoded",
    })
    try:
        with build_opener(NoRedirect()).open(request, timeout=15) as response:
            payload = json.loads(response.read(16384))
        token = payload.get("access_token") if isinstance(payload, dict) else None
        if not isinstance(token, str) or not re.fullmatch(r"[A-Za-z0-9._~-]+", token):
            raise ValueError
        return token
    except (OSError, ValueError, HTTPException):
        raise RuntimeError("SkyCofl could not exchange the authorization code.") from None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true", help="request write access in addition to read access")
    parser.add_argument("command", nargs=argparse.REMAINDER, help="local MCP command and arguments")
    args = parser.parse_args()
    command = args.command[1:] if args.command[:1] == ["--"] else args.command
    if not command:
        parser.error("supply a local MCP command after --")

    env = os.environ.copy()
    env.pop(TOKEN_ENV, None)
    verifier = secrets.token_urlsafe(32)
    try:
        code, redirect = authorize(verifier, "read write" if args.write else "read", env)
        token = exchange(code, redirect, verifier)
        os.execvpe(command[0], command, {**env, TOKEN_ENV: token})
    except KeyboardInterrupt:
        print("SkyCofl login canceled.", file=sys.stderr)
        return 130
    except RuntimeError as error:
        print(error, file=sys.stderr)
        return 1
    except OSError:
        print("Could not start the browser login or the local MCP command.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
