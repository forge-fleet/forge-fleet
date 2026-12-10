#!/usr/bin/env node
// The Forge Fleet agent-side process. One app, two roles:
//
//   forge-fleet-agent bridge   the loopback listener that starts Pi and relays its JSONL records to the Supervisor
//                              in the sidecar container (ADR-0045)
//   forge-fleet-agent steer    the Pi extension the Supervisor loads with -e; it serves /healthz and /steer and is
//                              imported by Pi, not run as a subcommand
//   forge-fleet-agent version  the pinned package version, asserted by the image build and its verify script
//
// The roles are separate modules because they run in different processes with opposite relationships to Pi: the
// bridge is Pi's parent and outlives it, the extension runs inside Pi. Sharing a package is what lets the loopback
// address, the start-frame allowlist, and the process-group reaper exist once.

import { startBridge } from './listener.mjs';
import forgeFleetSteer from './steer.mjs';
import { readFileSync } from 'node:fs';

function log(message) {
  process.stderr.write(`forge-fleet-agent: ${message}\n`);
}

function version() {
  const manifest = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8'));
  return manifest.version;
}

const [command] = process.argv.slice(2);

switch (command) {
  case 'bridge':
    startBridge({ log });
    break;
  case 'steer':
    // Pi loads the extension by importing it. Naming the subcommand keeps one discoverable entry point; it is not a
    // process this app starts.
    process.stdout.write('The steer extension is loaded by Pi with -e; it is not a command.\n');
    process.exitCode = 2;
    break;
  case 'version':
    process.stdout.write(`${version()}\n`);
    break;
  default:
    process.stderr.write('usage: forge-fleet-agent <bridge|steer|version>\n');
    process.exitCode = 2;
}

export { forgeFleetSteer };
