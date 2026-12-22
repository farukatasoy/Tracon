import { describe, expect, it } from 'vitest';
import { safeUrl } from './safe-url';

describe('safeUrl', () => {
  it('links an absolute http or https address and names its host', () => {
    expect(safeUrl('https://example.com/a?b=1')).toEqual({ href: 'https://example.com/a?b=1', host: 'example.com' });
    expect(safeUrl('http://example.com:8080')).toEqual({ href: 'http://example.com:8080/', host: 'example.com:8080' });
  });

  it.each([
    'javascript:alert(1)',
    'JavaScript:alert(1)',
    'java\nscript:alert(1)',
    ' \tjavascript:alert(1)',
    'data:text/html,<script>alert(1)</script>',
    'vbscript:msgbox(1)',
    'file:///etc/passwd',
    'ftp://example.com/',
    '//example.com/x',
    '/relative',
    'example.com',
    '',
    'https://user:password@example.com/',
    'https://trusted.example.com@evil.example.net/',
  ])('refuses %j', (value) => {
    expect(safeUrl(value)).toBeNull();
  });

  it('refuses what is not a string', () => {
    expect(safeUrl(null)).toBeNull();
    expect(safeUrl(42)).toBeNull();
  });

  it('shows an internationalized host in its ASCII form, so a look-alike does not read as the real one', () => {
    // The third letter is the Cyrillic U+0430.
    expect(safeUrl('https://ex\u0430mple.com/')?.host).toMatch(/^xn--/);
  });
});
