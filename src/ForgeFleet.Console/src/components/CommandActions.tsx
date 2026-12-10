import { useState } from 'react';
import type { CommandPermission, CommandPermissions } from '../types';
import { ConfirmationDialog } from './ConfirmationDialog';

export interface CommandValues {
  message?: string;
  inputTokenLimit?: number;
  outputTokenLimit?: number;
  requestLimit?: number;
  maxConcurrentRequests?: number;
}

interface PendingCommand {
  permission: CommandPermission;
  values: CommandValues;
}

function requiresConfirmation(permission: CommandPermission): boolean {
  return permission.confirmation !== 'NotRequired';
}

/**
 * The action list is exactly the permission read's allowed entries. There is no local table of
 * which command is legal in which run state: the server's projection is the only source.
 * SPEC §16.10, ADR-0035.
 */
export function CommandActions({
  runId,
  actorId,
  permissions,
  onSubmit,
}: {
  runId: number;
  actorId: string;
  permissions: CommandPermissions;
  onSubmit(permission: CommandPermission, values: CommandValues): void;
}) {
  const allowed = permissions.commands.filter((permission) => permission.allowed);
  const [pending, setPending] = useState<PendingCommand | null>(null);
  const [steerMessage, setSteerMessage] = useState('');
  const [inputTokenLimit, setInputTokenLimit] = useState('');
  const [outputTokenLimit, setOutputTokenLimit] = useState('');
  const [requestLimit, setRequestLimit] = useState('');
  const [maxConcurrentRequests, setMaxConcurrentRequests] = useState('');
  const [formError, setFormError] = useState<string | null>(null);

  function start(permission: CommandPermission, values: CommandValues) {
    if (requiresConfirmation(permission)) {
      setPending({ permission, values });
      return;
    }

    onSubmit(permission, values);
  }

  function submitBudget(permission: CommandPermission) {
    const limits = {
      inputTokenLimit: Number(inputTokenLimit),
      outputTokenLimit: Number(outputTokenLimit),
      requestLimit: Number(requestLimit),
      maxConcurrentRequests: Number(maxConcurrentRequests),
    };

    if (
      !Object.values(limits).every(
        (value) => Number.isSafeInteger(value) && value > 0,
      )
    ) {
      setFormError('Every budget limit must be a positive integer.');
      return;
    }

    setFormError(null);
    start(permission, limits);
  }

  if (allowed.length === 0) {
    return <p>No actions are available on this run right now.</p>;
  }

  return (
    <div className="command-actions">
      {allowed.map((permission) => {
        if (permission.type === 'Steer') {
          return (
            <form
              key={permission.type}
              className="action-form"
              onSubmit={(event) => {
                event.preventDefault();
                if (steerMessage.trim().length === 0) {
                  setFormError('A steer message is required.');
                  return;
                }

                setFormError(null);
                start(permission, { message: steerMessage });
              }}
            >
              <label htmlFor="steer-message">Steer message</label>
              <textarea
                id="steer-message"
                value={steerMessage}
                onChange={(event) => setSteerMessage(event.target.value)}
                required
              />
              <button type="submit">Send Steer</button>
            </form>
          );
        }

        if (permission.type === 'ExtendBudget') {
          return (
            <form
              key={permission.type}
              className="action-form budget-form"
              onSubmit={(event) => {
                event.preventDefault();
                submitBudget(permission);
              }}
            >
              <fieldset>
                <legend>Extend budget</legend>
                <label>
                  Input token limit
                  <input
                    type="number"
                    min="1"
                    value={inputTokenLimit}
                    onChange={(event) => setInputTokenLimit(event.target.value)}
                    required
                  />
                </label>
                <label>
                  Output token limit
                  <input
                    type="number"
                    min="1"
                    value={outputTokenLimit}
                    onChange={(event) => setOutputTokenLimit(event.target.value)}
                    required
                  />
                </label>
                <label>
                  Request limit
                  <input
                    type="number"
                    min="1"
                    value={requestLimit}
                    onChange={(event) => setRequestLimit(event.target.value)}
                    required
                  />
                </label>
                <label>
                  Max concurrent requests
                  <input
                    type="number"
                    min="1"
                    value={maxConcurrentRequests}
                    onChange={(event) => setMaxConcurrentRequests(event.target.value)}
                    required
                  />
                </label>
              </fieldset>
              <button type="submit">Send ExtendBudget</button>
            </form>
          );
        }

        return (
          <button
            key={permission.type}
            type="button"
            className={permission.type === 'Kill' ? 'danger' : undefined}
            onClick={() => start(permission, {})}
          >
            {permission.type}
          </button>
        );
      })}

      {formError ? (
        <p className="form-error" role="alert">
          {formError}
        </p>
      ) : null}

      {pending ? (
        <ConfirmationDialog
          command={pending.permission.type}
          actorId={actorId}
          runId={runId}
          onCancel={() => setPending(null)}
          onConfirm={() => {
            const accepted = pending;
            setPending(null);
            onSubmit(accepted.permission, accepted.values);
          }}
        />
      ) : null}
    </div>
  );
}
