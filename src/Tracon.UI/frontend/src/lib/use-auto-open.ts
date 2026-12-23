import { useEffect, useState } from 'react';

/**
 * Keeps a `<details>` group closed until it holds a value, then opens it once.
 *
 * The form can load after the group mounts, so the initial value alone would leave a stored
 * setting hidden. Clearing the last value does not close the group: it would collapse under the
 * hands of the person who is editing it.
 */
export function useAutoOpen(hasValue: boolean): [boolean, (open: boolean) => void] {
  const [open, setOpen] = useState(hasValue);

  useEffect(() => {
    if (hasValue) {
      setOpen(true);
    }
  }, [hasValue]);

  return [open, setOpen];
}
