import type { ReactNode } from 'react';
import { useT } from '../../lib/i18n';
import { Badge } from '../../components/ui';
import type { AgentSkillDefinition } from '../../lib/server-types';

/**
 * Where a skill was taken from: code, the tenant's store, or a skill root on disk.
 *
 * Code and disk share the info tone: both ship with the deployment and the console
 * cannot change either. A stored skill is the tenant's own and reads neutral.
 *
 * `hint: false` drops the tooltip: inside a checkbox label a focusable badge would be
 * a second control, and its text would join the checkbox's accessible name.
 */
export function SkillOriginBadge({
  origin,
  hint = true,
}: {
  origin: AgentSkillDefinition['origin'];
  hint?: boolean;
}): ReactNode {
  const t = useT();
  const describe = (key: 'skills.origin.codeHint' | 'skills.origin.diskHint' | 'skills.origin.databaseHint') =>
    hint ? t(key) : undefined;

  switch (origin) {
    case 'Code':
      return (
        <Badge tone="info" description={describe('skills.origin.codeHint')}>
          {t('skills.origin.code')}
        </Badge>
      );
    case 'Disk':
      return (
        <Badge tone="info" description={describe('skills.origin.diskHint')}>
          {t('skills.origin.disk')}
        </Badge>
      );
    default:
      return <Badge description={describe('skills.origin.databaseHint')}>{t('skills.origin.database')}</Badge>;
  }
}
