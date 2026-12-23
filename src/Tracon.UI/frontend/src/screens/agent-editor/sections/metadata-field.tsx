import type { Dispatch, ReactNode, SetStateAction } from 'react';
import { useT } from '../../../lib/i18n';
import { Button, TextInput } from '../../../components/ui';
import { hasUnsafeInteger, metadataProblems, type MetadataProblem, type MetadataRow } from '../advanced-fields';
import type { FormState } from '../model';

const PROBLEM_TEXT = {
  key: 'agentEditor.metadataKeyMissing',
  duplicate: 'agentEditor.metadataKeyDuplicate',
  json: 'agentEditor.metadataValueNotJson',
} as const satisfies Record<MetadataProblem, string>;

/** Key and value pairs stored with the definition. A value is text unless its JSON box is ticked. */
export function MetadataField({
  form,
  setForm,
}: {
  form: FormState;
  setForm: Dispatch<SetStateAction<FormState>>;
}): ReactNode {
  const t = useT();
  const problems = metadataProblems(form.metadata, form.stored?.metadata);

  const change = (index: number, patch: Partial<MetadataRow>): void =>
    setForm({
      ...form,
      metadata: form.metadata.map((row, position) => (position === index ? { ...row, ...patch } : row)),
    });

  return (
    <div role="group" aria-label={t('fields.metadata')}>
      <p className="mb-1 text-xs font-medium text-muted">{t('fields.metadata')}</p>
      <div className="flex flex-col gap-2">
        {form.metadata.map((row, index) => {
          const problem = problems[index] ?? null;

          return (
            <div key={index} className="flex flex-col gap-1">
              <div className="flex flex-wrap items-center gap-2">
                <TextInput
                  className="w-40 min-w-0"
                  value={row.key}
                  aria-label={t('agentEditor.metadataKey')}
                  aria-invalid={problem === 'key' || problem === 'duplicate' ? true : undefined}
                  placeholder={t('agentEditor.metadataKey')}
                  data-testid={`metadata-key-${index}`}
                  onChange={(event) => change(index, { key: event.target.value })}
                />
                <div className="min-w-0 flex-1">
                  <TextInput
                    value={row.value}
                    aria-label={t('agentEditor.metadataValue')}
                    aria-invalid={problem === 'json' ? true : undefined}
                    placeholder={t('agentEditor.metadataValue')}
                    data-testid={`metadata-value-${index}`}
                    onChange={(event) => change(index, { value: event.target.value })}
                  />
                </div>
                <label className="flex cursor-pointer items-center gap-1.5 text-sm">
                  <input
                    type="checkbox"
                    className="accent-[var(--tracon-accent)]"
                    data-testid={`metadata-json-${index}`}
                    checked={row.json}
                    onChange={(event) => change(index, { json: event.target.checked })}
                  />
                  JSON
                </label>
                <Button
                  type="button"
                  tone="ghost"
                  testId={`remove-metadata-${index}`}
                  onClick={() => setForm({ ...form, metadata: form.metadata.filter((_, position) => position !== index) })}
                >
                  {t('agentEditor.removeMetadata')}
                </Button>
              </div>
              {problem !== null && (
                <p role="alert" className="text-xs text-danger">
                  {t(PROBLEM_TEXT[problem])}
                </p>
              )}
              {row.json && hasUnsafeInteger(row.value) && <p className="text-sm text-warn">{t('agentEditor.unsafeInteger')}</p>}
            </div>
          );
        })}
        <Button
          type="button"
          testId="add-metadata"
          className="self-start"
          onClick={() => setForm({ ...form, metadata: [...form.metadata, { key: '', value: '', json: false }] })}
        >
          {t('agentEditor.addMetadata')}
        </Button>
      </div>
      <p className="mt-1 text-xs text-subtle">{t('agentEditor.metadataHint')}</p>
    </div>
  );
}
