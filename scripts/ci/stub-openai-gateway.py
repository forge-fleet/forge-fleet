#!/usr/bin/env python3
"""A one-completion OpenAI-compatible endpoint for the real-Pi smoke test.

The smoke test exists because a scripted `pi` cannot prove that real Pi accepts the provider entry
this adapter writes, or that it posts to the Gateway's `/chat/completions` path. This stub answers
one non-streaming or streaming completion and nothing else; it never contacts a provider and holds
no credential.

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
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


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

    def do_GET(self):
        if self.path.rstrip("/").endswith("/models"):
            self.send_json(200, {"object": "list", "data": [{"id": "test-model", "object": "model"}]})
        else:
            self.send_json(404, {"error": {"message": "not found"}})

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        try:
            request = json.loads(self.rfile.read(length) or b"{}")
        except json.JSONDecodeError:
            request = {}

        model = request.get("model", "test-model")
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
