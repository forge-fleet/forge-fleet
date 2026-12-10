import type { AgentEvent } from '../types';
import { formatInstant } from '../format';
import { EventSourceBadge } from './Badges';

export function EventHistory({ events }: { events: AgentEvent[] }) {
  if (events.length === 0) {
    return <p>No events have been recorded for this run.</p>;
  }

  return (
    <ol className="event-list">
      {events.map((event) => (
        <li key={event.eventId} className="event-row" data-source={event.source}>
          <div className="event-heading">
            <span className="event-sequence">#{event.sequence}</span>
            <span className="event-type">{event.type}</span>
            <EventSourceBadge source={event.source} />
          </div>
          <div className="event-detail">{formatInstant(event.occurredAt)}</div>
          {event.payload ? (
            <details>
              <summary>Payload</summary>
              <pre>{event.payload}</pre>
            </details>
          ) : null}
        </li>
      ))}
    </ol>
  );
}
