import type { AgentParameter, AgentParameterKind } from '@tracon/client';
import type { ReactNode } from 'react';
import { useT } from '../lib/i18n';
import { newParameter, PARAMETER_KINDS, parameterNameProblems, type ParameterNameProblem } from '../lib/parameters';
import { Button, Field, Select, TextInput } from './ui';

/**
 * The run parameters a definition declares, one row each: the name `{{name}}` refers to, its
 * kind, whether a run must supply it, its default and what the person starting a run reads.
 *
 * Shared by the agent editor and the workflow editor, so the two cannot disagree on what a
 * parameter is.
 *
 * A row edits the stored object in place and leaves every field it does not touch as it was
 * loaded, because a save replaces the whole definition. "No default" and "an empty default" are
 * different things: the first stops a run that must supply the value, the second sends empty
 * text. A box says which of the two the row means.
 */
export function ParameterSchemaEditor({
  parameters,
  onChange,
}: {
  parameters: readonly AgentParameter[];
  onChange: (parameters: AgentParameter[]) => void;
}): ReactNode {
  const t = useT();
  const problems = parameterNameProblems(parameters);
  const change = (index: number, patch: Partial<AgentParameter>): void =>
    onChange(parameters.map((parameter, position) => (position === index ? { ...parameter, ...patch } : parameter)));

  return (
    <div className="flex flex-col gap-3" data-testid="parameter-editor">
      {parameters.length === 0 && <p className="text-sm text-subtle">{t('parameterSchema.none')}</p>}

      {parameters.map((parameter, index) => (
        <ParameterRow
          // The position is the identity: a name is being typed and may repeat.
          key={index}
          index={index}
          parameter={parameter}
          problem={problems[index] ?? null}
          onChange={(patch) => change(index, patch)}
          onRemove={() => onChange(parameters.filter((_, position) => position !== index))}
        />
      ))}

      <Button testId="add-parameter" className="self-start" onClick={() => onChange([...parameters, newParameter()])}>
        {t('parameterSchema.add')}
      </Button>
    </div>
  );
}

function ParameterRow({
  index,
  parameter,
  problem,
  onChange,
  onRemove,
}: {
  index: number;
  parameter: AgentParameter;
  problem: ParameterNameProblem | null;
  onChange: (patch: Partial<AgentParameter>) => void;
  onRemove: () => void;
}): ReactNode {
  const t = useT();
  const hasDefault = parameter.defaultValue !== null && parameter.defaultValue !== undefined;
  const kind = parameter.kind;

  return (
    <div className="flex flex-col gap-3 rounded border border-line p-3">
      <div className="grid gap-3 sm:grid-cols-[minmax(0,1fr)_10rem]">
        <Field
          label={t('parameterSchema.name')}
          required
          hint={t('parameterSchema.nameHint')}
          error={problem === null ? undefined : t(problem === 'empty' ? 'parameterSchema.nameEmpty' : 'parameterSchema.nameDuplicate')}
        >
          {(ids) => (
            <TextInput
              {...ids}
              data-testid={`parameter-name-${index}`}
              value={parameter.name}
              onChange={(event) => onChange({ name: event.target.value })}
            />
          )}
        </Field>
        <Field label={t('parameterSchema.kind')}>
          <Select
            testId={`parameter-kind-${index}`}
            value={kind}
            onChange={(value) => onChange({ kind: value as AgentParameterKind })}
          >
            {PARAMETER_KINDS.map((option) => (
              <option key={option} value={option}>
                {option}
              </option>
            ))}
          </Select>
        </Field>
      </div>

      <Field label={t('parameterSchema.description')}>
        <TextInput
          data-testid={`parameter-description-${index}`}
          value={parameter.description ?? ''}
          onChange={(event) => onChange({ description: event.target.value.length > 0 ? event.target.value : null })}
        />
      </Field>

      <div className="flex flex-wrap gap-x-5 gap-y-2">
        <label className="flex cursor-pointer items-center gap-2 text-sm">
          <input
            type="checkbox"
            className="accent-[var(--tracon-accent)]"
            data-testid={`parameter-required-${index}`}
            checked={parameter.required === true}
            onChange={(event) => onChange({ required: event.target.checked })}
          />
          {t('parameterSchema.required')}
        </label>
        <label className="flex cursor-pointer items-center gap-2 text-sm">
          <input
            type="checkbox"
            className="accent-[var(--tracon-accent)]"
            data-testid={`parameter-has-default-${index}`}
            checked={hasDefault}
            onChange={(event) =>
              // A boolean has no empty value to start from.
              onChange({ defaultValue: event.target.checked ? (kind === 'Boolean' ? 'false' : '') : null })
            }
          />
          {t('parameterSchema.hasDefault')}
        </label>
      </div>

      {hasDefault && (
        <Field label={t('parameterSchema.default')}>
          {kind === 'Boolean' ? (
            <Select
              testId={`parameter-default-${index}`}
              value={parameter.defaultValue ?? ''}
              onChange={(value) => onChange({ defaultValue: value })}
            >
              {/* A stored word the box does not know stays a choice, so opening and saving keeps it. */}
              {parameter.defaultValue !== 'true' && parameter.defaultValue !== 'false' && (
                <option value={parameter.defaultValue ?? ''}>{parameter.defaultValue}</option>
              )}
              <option value="true">true</option>
              <option value="false">false</option>
            </Select>
          ) : (
            // Text for a number too: a number box would hide a stored default it cannot read.
            <TextInput
              data-testid={`parameter-default-${index}`}
              inputMode={kind === 'Number' ? 'decimal' : 'text'}
              value={parameter.defaultValue ?? ''}
              onChange={(event) => onChange({ defaultValue: event.target.value })}
            />
          )}
        </Field>
      )}

      <Button type="button" tone="ghost" className="self-start" testId={`remove-parameter-${index}`} onClick={onRemove}>
        {t('parameterSchema.remove')}
      </Button>
    </div>
  );
}
