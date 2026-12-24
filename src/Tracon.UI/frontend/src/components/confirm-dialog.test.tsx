import { useMutation } from '@tanstack/react-query';
import { useState, type ReactNode } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { act, fireEvent, renderScreen, screen, waitFor } from '../test/render';
import { ConfirmDialog } from './confirm-dialog';

/** The dialog as a screen uses it: `busy` and `error` come from a mutation, and the dialog stays open after it. */
function Host({ action, onSettled }: { action: () => Promise<unknown>; onSettled: () => void }): ReactNode {
  const [open, setOpen] = useState(true);
  const mutation = useMutation({ mutationFn: action, onSettled });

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

/** Lets what is already due run: the guard against the double click is released by the task after the click. */
const settle = (): Promise<void> => act(() => new Promise<void>((done) => setTimeout(done, 0)));

/**
 * Waits until the action has ended `times` times and the screen shows it. The mutation tells its screen from a timer of its
 * own, so one task after the answer the button can still be locked, and a click on a locked button is lost.
 */
const ended = async (onSettled: () => void, times: number): Promise<void> => {
  await settle();
  await waitFor(() => {
    expect(onSettled).toHaveBeenCalledTimes(times);
    expect(accept().disabled).toBe(false);
  });
};

describe('ConfirmDialog', () => {
  // The action answers before any render has seen it in flight, so `busy` never turns on.
  it('confirms again after an action that ended at once and left the dialog open', async () => {
    const action = vi.fn(() => Promise.resolve());
    const onSettled = vi.fn();
    renderScreen(<Host action={action} onSettled={onSettled} />);

    fireEvent.click(accept());
    await ended(onSettled, 1);
    expect(action).toHaveBeenCalledTimes(1);

    fireEvent.click(accept());
    await ended(onSettled, 2);
    expect(action).toHaveBeenCalledTimes(2);
  });

  it('confirms again after each refusal, also when the refusals are the same error', async () => {
    const refusal = new Error('Still in use.');
    const action = vi.fn(() => Promise.reject(refusal));
    const onSettled = vi.fn();
    renderScreen(<Host action={action} onSettled={onSettled} />);

    for (const attempt of [1, 2, 3]) {
      fireEvent.click(accept());
      await ended(onSettled, attempt);
      expect(action).toHaveBeenCalledTimes(attempt);
      expect(await screen.findByText(/Still in use/)).toBeTruthy();
    }
  });

  it('fires once for two clicks in a row, and stays closed to a third while the action runs', async () => {
    let finish: () => void = () => {};
    const action = vi.fn(() => new Promise<void>((resolve) => (finish = resolve)));
    const onSettled = vi.fn();
    renderScreen(<Host action={action} onSettled={onSettled} />);

    // Both events reach the button before the screen has drawn the action in flight.
    fireEvent.click(accept());
    fireEvent.click(accept());
    await settle();
    await waitFor(() => expect(accept().disabled).toBe(true));
    fireEvent.click(accept());
    expect(action).toHaveBeenCalledTimes(1);

    finish();
    await ended(onSettled, 1);
    fireEvent.click(accept());
    await waitFor(() => expect(action).toHaveBeenCalledTimes(2));
  });
});
