import type { ReactNode } from 'react';
import { Mono, Surface } from '../../../components/ui';
import { useT } from '../../../lib/i18n';
import { uneditedSettings } from '../advanced-fields';
import type { FormState } from '../model';

/** Names the stored settings that are in force and that no control of the screen shows. */
export function UneditedSettings({ form }: { form: FormState }): ReactNode {
  const t = useT();
  const names = uneditedSettings(form);

  if (names.length === 0) {
    return null;
  }

  return (
    <Surface as="p" tone="raised" className="mb-4 p-3 text-sm text-muted wrap-anywhere" testId="unedited-settings">
      {t('agentEditor.uneditedSettings')}{' '}
      {names.map((name, index) => (
        <span key={name}>
          {index > 0 && ', '}
          <Mono>{name}</Mono>
        </span>
      ))}
    </Surface>
  );
}
