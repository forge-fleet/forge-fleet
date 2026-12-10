#!/usr/bin/env python3
"""A one-completion OpenAI-compatible endpoint for the real-Pi smoke test.

The smoke test exists because a scripted `pi` cannot prove that real Pi accepts the provider entry
this adapter writes, or that it posts to the Gateway's `/chat/completions` path. This stub answers
one non-streaming or streaming completion and nothing else; it never contacts a provider and holds
no credential.

It is deliberately strict so the smoke job fails for the defects it was added to catch: a wrong
path (for example a `baseUrl` without `/v1`) is 404, a missing or wrong attempt token is 401, and
a body that is not a chat-completions request is 400. It also counts completions so the workflow
can assert that a completion was actually served rather than trusting `agent_end`.

Run it on a loopback port, then point the opt-in test at `http://127.0.0.1:<port>/v1`:

    python3 scripts/ci/stub-openai-gateway.py 8099 &
    FORGEFLEET_REAL_PI=1 \
    FORGEFLEET_PI_GATEWAY_BASE_URL=http://127.0.0.1:8099/v1 \
    FORGEFLEET_PI_MODEL=test-model \
    FORGEFLEET_PI_ATTEMPT_TOKEN=stub-token \
    dotnet test tests/unit/ForgeFleet.Supervisor.Tests --filter FullyQualifiedName~RealPi
"""

import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlsplit

EXPECTED_TOKEN = sys.argv[2] if len(sys.argv) > 2 else "stub-token"
STATS = {"requests": 0, "completions": 0}
STATS_LOCK = threading.Lock()


def bump(key):
    with STATS_LOCK:
        STATS[key] += 1


def snapshot():
    with STATS_LOCK:
        return dict(STATS)


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, fmt, *args):
        # Log to stderr so a workflow captures it as a step log, not as a protocol response.
        print(fmt % args, file=sys.stderr, flush=True)

    def send_json(self, status, body):
        payload = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def request_path(self):
        return urlsplit(self.path).path

    def auth_state(self):
        authorization = self.headers.get("Authorization")
        if not authorization:
            return "absent"
        return "valid" if authorization == f"Bearer {EXPECTED_TOKEN}" else "invalid"

    def do_GET(self):
        path = self.request_path()
        if path == "/__stats":
            self.send_json(200, snapshot())
        elif path == "/v1/models":
            self.send_json(200, {"object": "list", "data": [{"id": "test-model", "object": "model"}]})
        else:
            self.send_json(404, {"error": {"message": f"unexpected path {path}"}})

    def do_POST(self):
        path = self.request_path()
        auth = self.auth_state()
        bump("requests")

        if path != "/v1/chat/completions":
            print(f"request POST {path} auth={auth} model=- status=404", file=sys.stderr, flush=True)
            self.send_json(404, {"error": {"message": f"unexpected path {path}"}})
            return

        if auth != "valid":
            print(f"request POST {path} auth={auth} model=- status=401", file=sys.stderr, flush=True)
            self.send_json(401, {"error": {"message": "missing or invalid attempt token"}})
            return

        length_header = self.headers.get("Content-Length")
        if length_header is None:
            print(f"request POST {path} auth={auth} model=- status=411", file=sys.stderr, flush=True)
            self.send_json(411, {"error": {"message": "Content-Length is required"}})
            return

        try:
            length = int(length_header)
            request = json.loads(self.rfile.read(length))
        except (ValueError, json.JSONDecodeError, UnicodeDecodeError):
            print(f"request POST {path} auth={auth} model=- status=400", file=sys.stderr, flush=True)
            self.send_json(400, {"error": {"message": "body is not valid chat-completions JSON"}})
            return

        model = request.get("model") if isinstance(request, dict) else None
        if not isinstance(model, str) or not model:
            print(f"request POST {path} auth={auth} model=- status=400", file=sys.stderr, flush=True)
            self.send_json(400, {"error": {"message": "body has no model id"}})
            return

        if not isinstance(request.get("messages"), list):
            print(f"request POST {path} auth={auth} model={model} status=400", file=sys.stderr, flush=True)
            self.send_json(400, {"error": {"message": "body has no messages array"}})
            return

        bump("completions")
        print(f"request POST {path} auth={auth} model={model} status=200", file=sys.stderr, flush=True)

        if not request.get("stream"):
            self.send_json(
                200,
                {
                    "id": "chatcmpl-stub",
                    "object": "chat.completion",
                    "created": int(time.time()),
                    "model": model,
                    "choices": [
                        {
                            "index": 0,
                            "message": {"role": "assistant", "content": "OK"},
                            "finish_reason": "stop",
                        }
                    ],
                    "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
                },
            )
            return

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.end_headers()

        def chunk(delta, finish=None):
            return {
                "id": "chatcmpl-stub",
                "object": "chat.completion.chunk",
                "created": int(time.time()),
                "model": model,
                "choices": [{"index": 0, "delta": delta, "finish_reason": finish}],
            }

        for event in (chunk({"role": "assistant"}), chunk({"content": "OK"}), chunk({}, "stop")):
            self.wfile.write(f"data: {json.dumps(event)}\n\n".encode())
            self.wfile.flush()

        usage = {
            "id": "chatcmpl-stub",
            "object": "chat.completion.chunk",
            "created": int(time.time()),
            "model": model,
            "choices": [],
            "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2},
        }
        self.wfile.write(f"data: {json.dumps(usage)}\n\n".encode())
        self.wfile.write(b"data: [DONE]\n\n")
        self.wfile.flush()
        self.close_connection = True


if __name__ == "__main__":
    ThreadingHTTPServer(("127.0.0.1", int(sys.argv[1])), Handler).serve_forever()
