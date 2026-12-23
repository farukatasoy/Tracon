import type { Dispatch, ReactNode, SetStateAction } from 'react';
import type { AgentParameter } from '@tracon/client';
import { useT } from '../lib/i18n';
import { Field, Select, TextInput } from './ui';

type Values = Record<string, string>;

/**
 * One input per declared parameter: a checkbox or a choice for a `Boolean`, a number
 * box for a `Number`, text otherwise.
 *
 * Shared by the two screens that start a run with values - the playground (an
 * agent's schema) and a workflow's run panel (the workflow's) - so the two
 * cannot disagree on what a `Boolean` looks like. The kind only labels the
 * input; every value travels as a string.
 */
export function ParameterInputs({
  schema,
  values,
  onChange,
  title,
  testId,
  disabled = false,
}: {
  schema: readonly AgentParameter[];
  values: Values;
  onChange: Dispatch<SetStateAction<Values>>;
  title: string;
  testId: string;
  disabled?: boolean;
}): ReactNode {
  if (schema.length === 0) {
    return null;
  }

  return (
    <div data-testid={testId} className="flex flex-col gap-2">
      <p className="text-xs font-medium text-subtle uppercase">{title}</p>
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-3">
        {schema.map((parameter) => (
          <Field key={parameter.name} label={parameter.name} required={parameter.required} hint={parameter.description}>
            {parameter.kind === 'Boolean' ? (
              <BooleanInput
                parameter={parameter}
                value={values[parameter.name]}
                disabled={disabled}
                onChange={(value) => onChange((current) => withValue(current, parameter.name, value))}
              />
            ) : (
              <TextInput
                type={parameter.kind === 'Number' ? 'number' : 'text'}
                value={values[parameter.name] ?? parameter.defaultValue ?? ''}
                placeholder={parameter.defaultValue ?? undefined}
                disabled={disabled}
                onChange={(event) => onChange((current) => ({ ...current, [parameter.name]: event.target.value }))}
              />
            )}
          </Field>
        ))}
      </div>
    </div>
  );
}

/** The values with one of them set, or taken out: a parameter with no value is one the run does not send. */
function withValue(values: Values, name: string, value: string | null): Values {
  const next = { ...values };

  if (value === null) {
    delete next[name];
  } else {
    next[name] = value;
  }

  return next;
}

/**
 * A checkbox has two states, so it can only stand for a parameter that has a value from the start: a default of `true`
 * or `false`. Any other one is a choice that also shows what the run sends when nobody chooses: nothing, or the default
 * as it is written (the server puts that text into the instructions, it does not read it as a yes or a no). An unticked
 * box there would say `false` while the run sends no value, and a required one would keep Run closed for no visible reason.
 */
function BooleanInput({
  parameter,
  value,
  disabled,
  onChange,
}: {
  parameter: AgentParameter;
  value: string | undefined;
  disabled: boolean;
  /** `null` takes the value back. */
  onChange: (value: string | null) => void;
}): ReactNode {
  const t = useT();
  const fallback = parameter.defaultValue ?? null;

  if (fallback === 'true' || fallback === 'false') {
    return (
      <input
        type="checkbox"
        checked={(value ?? fallback) === 'true'}
        disabled={disabled}
        onChange={(event) => onChange(event.target.checked ? 'true' : 'false')}
        className="size-4"
      />
    );
  }

  return (
    <Select value={value ?? ''} disabled={disabled} onChange={(next) => onChange(next.length === 0 ? null : next)}>
      <option value="">
        {fallback === null && parameter.required
          ? t('parameterInputs.choose')
          : fallback === null || fallback.length === 0
            ? t('parameterInputs.notSet')
            : fallback}
      </option>
      <option value="true">true</option>
      <option value="false">false</option>
    </Select>
  );
}

/**
 * Whether a required parameter has neither a value nor a default. A run with
 * one never starts on the server either (the parameter gate answers `400`);
 * the screen blocks it first so the person sees why before a round trip.
 *
 * An empty string is a default: the server binds empty text for it, so it
 * blocks nothing.
 */
export function hasMissingRequiredParameter(schema: readonly AgentParameter[], values: Values): boolean {
  return schema.some(
    (parameter) =>
      parameter.required &&
      (parameter.defaultValue === null || parameter.defaultValue === undefined) &&
      (values[parameter.name] ?? '').trim().length === 0,
  );
}
