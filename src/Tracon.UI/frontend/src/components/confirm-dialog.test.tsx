import { useMutation } from '@tanstack/react-query';
import { useState, type ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { act, fireEvent, renderScreen, screen } from '../test/render';
import { ConfirmDialog } from './confirm-dialog';

/** The dialog as a screen uses it: `busy` and `error` come from a mutation, and the dialog stays open after it. */
function Host({ action }: { action: () => Promise<unknown> }): ReactNode {
  const [open, setOpen] = useState(true);
  const mutation = useMutation({ mutationFn: action });

  return (
    <ConfirmDialog
      open={open}
      onClose={() => setOpen(false)}
      onConfirm={() => mutation.mutate()}
      title="Delete"
      consequence="It cannot be undone."
      confirmLabel="Delete it"
      busy={mutation.isPending}
      error={mutation.error}
    />
  );
}

const accept = (): HTMLButtonElement => screen.getByTestId('confirm-accept') as HTMLButtonElement;

/** Lets everything that is already due run: the answers, and the render that follows them. */
const settle = (): Promise<void> => act(() => new Promise<void>((done) => setTimeout(done, 0)));

describe('ConfirmDialog', () => {
  // The action answers before any render has seen it in flight, so `busy` never turns on.
  it('confirms again after an action that ended at once and left the dialog open', async () => {
    const action = vi.fn(() => Promise.resolve());
    renderScreen(<Host action={action} />);

    fireEvent.click(accept());
    await settle();
    expect(action).toHaveBeenCalledTimes(1);

    fireEvent.click(accept());
    await settle();
    expect(action).toHaveBeenCalledTimes(2);
  });

  it('confirms again after each refusal, also when the refusals are the same error', async () => {
    const refusal = new Error('Still in use.');
    const action = vi.fn(() => Promise.reject(refusal));
    renderScreen(<Host action={action} />);

    for (const attempt of [1, 2, 3]) {
      fireEvent.click(accept());
      await settle();
      expect(action).toHaveBeenCalledTimes(attempt);
      expect(screen.getByText(/Still in use/)).toBeTruthy();
    }
  });

  it('fires once for two clicks in a row, and stays closed to a third while the action runs', async () => {
    let finish: () => void = () => {};
    const action = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)));
    renderScreen(<Host action={action} />);

    // Both events reach the button before the screen has drawn the action in flight.
    fireEvent.click(accept());
    fireEvent.click(accept());
    await settle();
    expect(accept().disabled).toBe(true);
    fireEvent.click(accept());
    expect(action).toHaveBeenCalledTimes(1);

    finish();
    await settle();
    fireEvent.click(accept());
    await settle();
    expect(action).toHaveBeenCalledTimes(2);
  });
});
