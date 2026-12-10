// A start frame is the one control record the Supervisor sends before the byte relay begins: an executable, its
// arguments, a working directory, and an allowlisted environment.
//
// Only the environment is constrained. The executable, arguments, and working directory are not, so in practice the
// frame *is* a run-a-command channel to anything that can open the Pod's loopback. That is acceptable only because every
// process in the agent container already runs as the same uid and can start its own processes: the frame crosses no
// privilege boundary inside the container. It must not be described as a sandbox, and a future split of the agent
// container into more than one trust level would have to restrict these three fields, not just the environment.
//
// The attempt token never travels here. Pi reads it from models.json in the agent directory the frame names, and the
// steer key reaches the extension through a file the same directory holds. A frame that names any other environment
// variable is refused rather than filtered, so a Supervisor that believes it passed a credential learns it did not.
// SPEC §16.3, §17, LLM-01.

// The largest frame this bridge buffers before it is framed. A memory guard, not a protocol ceiling.
export const MAX_START_FRAME_BYTES = 1024 * 1024;

// Names copied from the bridge's own environment into Pi's. A coding agent needs a shell to resolve executables, a
// home for its caches, and a locale; it needs nothing that names a credential. This mirrors the Supervisor's own
// allowlist so the two containers start Pi the same way.
export const BASE_ENVIRONMENT = [
  'PATH',
  'HOME',
  'TMPDIR',
  'TMP',
  'TEMP',
  'LANG',
  'LC_ALL',
  'TERM',
  'USER',
  'LOGNAME',
  'SHELL',
];

// The only names a frame may add, beside the base allowlist above.
export const REQUEST_ENVIRONMENT = new Set([
  'PI_CODING_AGENT_DIR',
  'FORGEFLEET_STEER_PORT',
  'FORGEFLEET_STEER_KEY_FILE',
  'FORGEFLEET_STEER_KEY_HEADER',
]);

export const DEFAULT_EXECUTABLE = 'pi';

const isObject = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);

function requireObject(parsed) {
  if (!isObject(parsed)) {
    throw new TypeError('the start frame must be a JSON object');
  }

  if (parsed.type !== 'start') {
    throw new Error('the first record must be a start frame');
  }
}

function requireArguments(arguments_) {
  if (!Array.isArray(arguments_) || !arguments_.every((value) => typeof value === 'string')) {
    throw new TypeError('the start frame must carry an array of string arguments');
  }

  return arguments_;
}

function requireWorkingDirectory(workingDirectory) {
  if (typeof workingDirectory !== 'string' || workingDirectory.length === 0) {
    throw new TypeError('the start frame must carry a working directory');
  }

  return workingDirectory;
}

// The base allowlist is copied from the bridge's own environment; a frame may add only the names in
// REQUEST_ENVIRONMENT. Anything else is refused rather than dropped, so a Supervisor that believes it passed a
// credential learns it did not. A credential never travels in a frame. SPEC §17, LLM-01.
function childEnvironment(requested, environment) {
  const child = {};
  for (const name of BASE_ENVIRONMENT) {
    if (typeof environment[name] === 'string') {
      child[name] = environment[name];
    }
  }

  if (!isObject(requested)) {
    throw new TypeError('the start frame must carry an environment object');
  }

  for (const [name, value] of Object.entries(requested)) {
    if (!REQUEST_ENVIRONMENT.has(name)) {
      // Naming the variable is safe: the refusal is about the name, and a value is never logged or echoed.
      throw new Error(`the start frame carries '${name}', which is not in the bridge's environment allowlist`);
    }

    if (typeof value !== 'string') {
      throw new TypeError(`the start frame's '${name}' is not a string`);
    }

    child[name] = value;
  }

  return child;
}

export function parseStartFrame(line, environment) {
  let parsed;
  try {
    parsed = JSON.parse(line);
  } catch {
    throw new TypeError('the start frame is not valid JSON');
  }

  requireObject(parsed);

  return {
    id: typeof parsed.id === 'string' && parsed.id.length > 0 ? parsed.id : 'start',
    executable: typeof parsed.executable === 'string' && parsed.executable.length > 0
      ? parsed.executable
      : DEFAULT_EXECUTABLE,
    arguments: requireArguments(parsed.arguments),
    workingDirectory: requireWorkingDirectory(parsed.workingDirectory),
    environment: childEnvironment(parsed.environment, environment),
  };
}

// The id of a frame that failed to parse, so the refusal still correlates with the request the Supervisor sent.
export function readStartFrameId(line) {
  try {
    const parsed = JSON.parse(line);
    return typeof parsed?.id === 'string' && parsed.id.length > 0 ? parsed.id : null;
  } catch {
    return null;
  }
}
