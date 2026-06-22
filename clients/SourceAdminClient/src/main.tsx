import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { App } from './App';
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

// basename matches vite.config.ts `base: '/admin/'`. Without it, react-router
// would interpret the leading `/admin` segment as a route and never match.
createRoot(rootEl).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <BrowserRouter basename="/admin">
        <App />
      </BrowserRouter>
    </QueryClientProvider>
  </StrictMode>,
);
