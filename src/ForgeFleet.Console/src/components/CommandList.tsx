import type { CommandSummary } from '../types';
import { formatInstant } from '../format';
import { DeliveryStatusBadge } from './Badges';

export function CommandList({ commands }: { commands: CommandSummary[] }) {
  if (commands.length === 0) {
    return <p>No commands have been submitted.</p>;
  }

  return (
    <ol className="command-list">
      {commands.map((command) => (
        <li key={command.commandId} className="command-row">
          <div className="command-heading">
            <span className="command-type">{command.type}</span>
            <DeliveryStatusBadge status={command.deliveryStatus} />
          </div>
          <div className="command-detail">
            #{command.sequence} · {command.mode} · submitted by {command.actorId} ·{' '}
            {formatInstant(command.createdAt)}
          </div>
          <div className="command-detail">
            {command.leaseEpoch === null
              ? 'Not delivered yet'
              : `Delivered at lease epoch ${command.leaseEpoch}`}
          </div>
        </li>
      ))}
    </ol>
  );
}
