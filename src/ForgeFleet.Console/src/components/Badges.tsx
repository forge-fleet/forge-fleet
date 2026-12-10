import type {
  AgentEventSource,
  AgentRunOutcome,
  AgentRunState,
  CommandDeliveryStatus,
  TaskState,
} from '../types';

export function StateBadge({ state }: { state: AgentRunState | TaskState }) {
  return <span className={`badge badge-state badge-${state.toLowerCase()}`}>{state}</span>;
}

export function OutcomeBadge({ outcome }: { outcome: AgentRunOutcome | null }) {
  if (outcome === null) {
    return null;
  }

  return <span className={`badge badge-outcome badge-${outcome.toLowerCase()}`}>{outcome}</span>;
}

/**
 * Delivery status is not one scale. Accepted proves only persistence; Applied is the adapter's
 * confirmation; both must stay readable, so the word and a distinct class are always rendered.
 * SPEC §12.3, §16.4.
 */
export function DeliveryStatusBadge({ status }: { status: CommandDeliveryStatus }) {
  return (
    <span className={`badge badge-delivery badge-delivery-${status.toLowerCase()}`} data-status={status}>
      {status}
    </span>
  );
}

/** An agent's event is evidence of a claim, never of the platform's observed state. SPEC §11.4. */
export function EventSourceBadge({ source }: { source: AgentEventSource }) {
  const selfReported = source === 'SelfReported';

  return (
    <span
      className={`badge ${selfReported ? 'badge-self-reported' : 'badge-observed'}`}
      title={
        selfReported
          ? 'The agent reported this event; it is not independently observed.'
          : 'The platform observed this event.'
      }
    >
      {selfReported ? 'Self-reported (SelfReported)' : 'Observed'}
    </span>
  );
}
