// Forge Fleet Pi steering extension — one role of the `@forge-fleet/agent` package.
//
// The Supervisor starts Pi with this package loaded by an explicit `-e` path and with three non-secret environment
// values: the loopback HTTP port, the path to a 0600 file holding the attempt's steer key, and the header carrying
// that key. The extension reads the key once, unlinks the file, and serves only /healthz and /steer on 127.0.0.1. A
// missing or wrong key is refused before pi.sendUserMessage(), so it cannot arrive as a silently queued turn. This is
// the extension channel ADR-0043 chose; it deliberately has no dependency on the Supervisor's .NET types.

import { timingSafeEqual } from "node:crypto";
import { readFileSync, unlinkSync } from "node:fs";
import { createServer } from "node:http";
import { LOOPBACK } from "./loopback.mjs";

const MAX_BODY_BYTES = 64 * 1024;
const DEFAULT_KEY_HEADER = "x-forgefleet-steer-key";
const KEY_HEADER = (process.env.FORGEFLEET_STEER_KEY_HEADER || DEFAULT_KEY_HEADER).toLowerCase();
const VERSION = "1.0.0";

function readAttemptKey() {
  const path = process.env.FORGEFLEET_STEER_KEY_FILE;
  if (!path) return null;

  try {
    const key = readFileSync(path, "utf8").trim();
    // The key lives only in this process from here on. The adapter also treats the file as ephemeral and removes
    // the directory on stop, so a failed read leaves no usable channel rather than a long-lived credential file.
    unlinkSync(path);
    return key.length > 0 ? key : null;
  } catch {
    return null;
  }
}

function sameKey(expected, presented) {
  if (typeof presented !== "string") return false;
  const a = Buffer.from(expected, "utf8");
  const b = Buffer.from(presented, "utf8");
  return a.length === b.length && timingSafeEqual(a, b);
}

function reply(response, status, body) {
  const payload = JSON.stringify(body);
  response.writeHead(status, {
    "Content-Type": "application/json",
    "Content-Length": Buffer.byteLength(payload),
    "Cache-Control": "no-store",
  });
  response.end(payload);
}

function readJson(request) {
  return new Promise((resolve, reject) => {
    let body = "";
    request.setEncoding("utf8");
    request.on("data", (chunk) => {
      if (body.length + chunk.length > MAX_BODY_BYTES) {
        reject(new Error("body too large"));
        request.destroy();
        return;
      }
      body += chunk;
    });
    request.on("end", () => {
      try {
        resolve(JSON.parse(body));
      } catch (error) {
        reject(error);
      }
    });
    request.on("error", reject);
  });
}

export default function forgeFleetSteer(pi) {
  const port = Number.parseInt(process.env.FORGEFLEET_STEER_PORT ?? "", 10);
  const key = readAttemptKey();
  if (!Number.isInteger(port) || port <= 0 || port > 65535 || !key) return;

  const server = createServer(async (request, response) => {
    if (!sameKey(key, request.headers[KEY_HEADER])) {
      reply(response, 401, { accepted: false, detail: "steer key rejected" });
      return;
    }

    if (request.method === "GET" && request.url === "/healthz") {
      reply(response, 200, { ok: true, version: VERSION });
      return;
    }

    if (request.method !== "POST" || request.url !== "/steer") {
      reply(response, 404, { accepted: false, detail: "not found" });
      return;
    }

    try {
      const body = await readJson(request);
      if (typeof body?.message !== "string" || body.message.length === 0) {
        reply(response, 400, { accepted: false, detail: "message is required" });
        return;
      }

      // Pi accepts the message into the current turn before this returns. A throw is a refusal, not a queued
      // fallback, and the Supervisor still reports acceptance rather than the agent having complied.
      pi.sendUserMessage(body.message, { deliverAs: "steer" });
      reply(response, 200, { accepted: true, disposition: "steer" });
    } catch {
      reply(response, 400, { accepted: false, detail: "the instruction was not accepted" });
    }
  });

  server.on("clientError", (_error, socket) => {
    socket.end("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
  });

  // A port already held by another session is not a reason to crash Pi: the health check fails and that session is
  // queue-only. The first steerable session owns the configured port; per-session ports are a separate change.
  server.on("error", () => {});
  server.listen(port, LOOPBACK);
  pi.on("session_shutdown", () => server.close());
}
