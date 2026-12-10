import type { AgentCommandType } from '../types';

/**
 * A confirmation is bound to the command that was read as requiring it and to the authenticated
 * actor who will submit it. Declining closes this step without calling the API.
 */
export function ConfirmationDialog({
  command,
  actorId,
  runId,
  onConfirm,
  onCancel,
}: {
  command: AgentCommandType;
  actorId: string;
  runId: number;
  onConfirm(): void;
  onCancel(): void;
}) {
  return (
    <div
      className="confirmation-backdrop"
      role="dialog"
      aria-modal="true"
      aria-labelledby="confirmation-title"
    >
      <div className="confirmation-panel">
        <h3 id="confirmation-title">Confirm {command}</h3>
        <p>
          Command <strong>{command}</strong> will be submitted to run <strong>{runId}</strong> as{' '}
          <strong>{actorId}</strong>.
        </p>
        <p className="muted">This action requires explicit confirmation.</p>
        <div className="confirmation-actions">
          <button type="button" onClick={onCancel}>
            Cancel
          </button>
          <button type="button" className="danger" onClick={onConfirm}>
            Confirm {command}
          </button>
        </div>
      </div>
    </div>
  );
}
