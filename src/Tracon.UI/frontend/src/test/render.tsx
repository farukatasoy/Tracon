import type { ReactElement, ReactNode } from 'react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { render, type RenderOptions } from '@testing-library/react';
import { LocaleProvider } from '../lib/i18n';
import { createQueryClient } from '../lib/query-client';
import { RouterProvider } from '../lib/router';

export function createTestQueryClient(): QueryClient {
  return createQueryClient({
    defaultOptions: {
      // A retried failed query would leave a screen stuck on its loading
      // state well past this test's own timeout; every fixture failure here
      // is meant to be seen on the first try.
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
}

function providers(queryClient?: QueryClient): (props: { children: ReactNode }) => ReactElement {
  return function Providers({ children }) {
    return (
      <QueryClientProvider client={queryClient ?? createTestQueryClient()}>
        <LocaleProvider>
          <RouterProvider>{children}</RouterProvider>
        </LocaleProvider>
      </QueryClientProvider>
    );
  };
}

/**
 * Renders a screen (or section) component with the same providers `app.tsx`
 * wraps it in at runtime — query client, locale, router — minus `AccessGate`
 * and `Layout`, which a screen-level test has no reason to exercise. Pass a
 * `queryClient` to read what the screen's queries answered: a screen that draws
 * nothing for an answer has no other sign that it has read it.
 */
export function renderScreen(
  ui: ReactElement,
  { queryClient, ...options }: Omit<RenderOptions, 'wrapper'> & { queryClient?: QueryClient } = {},
) {
  return render(ui, { wrapper: providers(queryClient), ...options });
}

export * from '@testing-library/react';
