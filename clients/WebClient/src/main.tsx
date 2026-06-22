import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { App } from './App';
import { ReceiverRuntimeStatusProvider } from './hooks/useReceiverRuntimeStatus';
import './index.css';

// Single QueryClient for the whole SPA. retry=false matches the operator's
// expectation that a failed fetch surfaces immediately in the UI rather than
// silently sitting in a retry loop (file logs cover transient failures).
const queryClient = new QueryClient({
  defaultOptions: {
    queries: { retry: false, refetchOnWindowFocus: false },
    mutations: { retry: false },
  },
});

const rootEl = document.getElementById('root');
if (rootEl === null) {
  throw new Error('Mount target #root missing from index.html');
}

// No basename — Receiver serves WebClient off `/` per CLAUDE.md §"Browser-facing
// surface only on Receiver". Source's SourceAdminClient uses '/admin'; ours is
// root because it IS the operator-facing surface.
createRoot(rootEl).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      {/* One runtime-status WebSocket for the whole SPA. Above BrowserRouter so
          the connection survives route changes and every page/header shares the
          same {status, connection} — see ReceiverRuntimeStatusProvider. */}
      <ReceiverRuntimeStatusProvider>
        <BrowserRouter>
          <App />
        </BrowserRouter>
      </ReceiverRuntimeStatusProvider>
    </QueryClientProvider>
  </StrictMode>,
);
