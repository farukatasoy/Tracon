/** An address the console may link to, and the host a reader checks before clicking it. */
export interface SafeUrl {
  href: string;
  host: string;
}

/**
 * Reads an address from content the console does not control (a citation a model
 * or a tool returned) and returns it only when it is safe to link to: an absolute
 * `http` or `https` address without user information. Anything else is shown as
 * text, never as a link.
 *
 * `URL` normalizes what a string match would miss: a scheme written in capitals,
 * or with a tab or newline inside it, is still `javascript:`. The host of an
 * internationalized name comes back in its ASCII (`xn--`) form, so a look-alike
 * host does not read as the real one.
 */
export function safeUrl(value: unknown): SafeUrl | null {
  if (typeof value !== 'string') {
    return null;
  }

  let url: URL;

  try {
    // No base: a relative or protocol-relative address is not one of these.
    url = new URL(value);
  } catch {
    return null;
  }

  if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username !== '' || url.password !== '') {
    return null;
  }

  return { href: url.href, host: url.host };
}
