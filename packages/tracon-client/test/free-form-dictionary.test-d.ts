import { expectTypeOf, test } from 'vitest';
import type { components } from '../src/schema.js';

type Schemas = components['schemas'];

/**
 * A dictionary whose values the document cannot narrow is a string-keyed bag of `unknown` values. Written as a bare
 * `type: object` it came out as `Record<string, never>`: no key could be read or written.
 *
 * These are compile-time assertions, so the type check of this package is the gate.
 */

test('the arguments of a tool call take values and are read as unknown', () => {
  const call: Schemas['AIContentFunctionCallContent'] = {
    $type: 'functionCall',
    callId: 'call-1',
    name: 'get_weather',
    arguments: { city: 'Ankara', days: 3 },
  };

  expectTypeOf(call.arguments?.['city']).toBeUnknown();
  expectTypeOf<Schemas['AIContentFunctionCallContent']['arguments']>().toEqualTypeOf<
    { [key: string]: unknown } | null | undefined
  >();
  expectTypeOf<Schemas['ToolCallContentMcpServerToolCallContent']['arguments']>().toEqualTypeOf<
    { [key: string]: unknown } | null | undefined
  >();
});

test('the additional properties of a message, its content and its annotations take values', () => {
  type Bag = { [key: string]: unknown } | null | undefined;

  expectTypeOf<Schemas['ChatMessage']['additionalProperties']>().toEqualTypeOf<Bag>();
  expectTypeOf<Schemas['AIContentTextContent']['additionalProperties']>().toEqualTypeOf<Bag>();
  expectTypeOf<Schemas['AIContentBase']['additionalProperties']>().toEqualTypeOf<Bag>();
  expectTypeOf<Schemas['AIAnnotationBase']['additionalProperties']>().toEqualTypeOf<Bag>();
});
