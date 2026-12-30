import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { DemoProvider } from "@/components/optimizer/engine";
import { Backup } from "@/components/optimizer/advanced";

function installDesktopWebViewMock(
  responder: (action: string, id: string, payload: unknown) => { id: string; ok: boolean; result?: unknown },
) {
  const listeners = new Set<(event: { data: unknown }) => void>();
  const postMessage = vi.fn((raw: string) => {
    const req = JSON.parse(raw) as { id: string; action: string; payload?: unknown };
    const resp = responder(req.action, req.id, req.payload);
    queueMicrotask(() => {
      const data = JSON.stringify({ type: "rpc-response", ...resp });
      listeners.forEach((fn) => fn({ data }));
    });
  });

  (window as unknown as { chrome?: unknown }).chrome = {
    webview: {
      postMessage,
      addEventListener: (_type: string, fn: (event: { data: unknown }) => void) => listeners.add(fn),
      removeEventListener: (_type: string, fn: (event: { data: unknown }) => void) => listeners.delete(fn),
    },
  };
  return { postMessage };
}

afterEach(() => {
  cleanup();
  delete (window as unknown as { chrome?: unknown }).chrome;
});

describe("Backup desktop backend integration", () => {
  it("loads only valid persisted backups, hides failed/unsupported records, and wires Restore & Restore All Backups", async () => {
    const { postMessage } = installDesktopWebViewMock((action, id) => {
      if (action === "backup:list") {
        return {
          id,
          ok: true,
          result: {
            transactions: [
              {
                transactionId: "tx-valid-1",
                optimizationId: "input-opt",
                optimizationName: "Input Optimization",
                category: "Registry",
                timestamp: "2026-12-30T11:45:30Z",
                status: "BACKED_UP",
                canRollback: true,
                sha256Hash: "abc123",
              },
              {
                transactionId: "tx-failed-2",
                optimizationName: "Failed Optimization",
                status: "BACKUP_WRITE_FAILED",
                canRollback: false,
              },
            ],
            v4Backups: [
              {
                backupId: "v4-unsupported-3",
                name: "Unsupported Op",
                status: "BACKUP_UNSUPPORTED",
              },
            ],
          },
        };
      }
      if (action === "backup:restore-transaction" || action === "backup:restore-full") {
        return { id, ok: true, result: { success: true, restoredCount: 1, failedCount: 0 } };
      }
      return { id, ok: true, result: {} };
    });

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <QueryClientProvider client={qc}>
        <DemoProvider>
          <Backup />
        </DemoProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText(/Input Optimization/)).toBeTruthy();
    expect(screen.queryByText(/Failed Optimization/)).toBeNull();
    expect(screen.queryByText(/Unsupported Op/)).toBeNull();
    expect(screen.queryByRole("button", { name: "Create Backup" })).toBeNull();

    fireEvent.click(screen.getByRole("button", { name: "Details" }));
    expect(screen.getByText(/tx-valid-1/)).toBeTruthy();

    fireEvent.click(screen.getByRole("button", { name: "Restore" }));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm operation" }));
    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string; payload?: unknown });
      expect(calls.find((c) => c.action === "backup:restore-transaction")?.payload).toEqual({
        transactionId: "tx-valid-1",
      });
    });

    fireEvent.click(screen.getByRole("button", { name: "Restore All Backups" }));
    fireEvent.click(await screen.findByRole("button", { name: "Confirm operation" }));
    await waitFor(() => {
      const calls = postMessage.mock.calls.map((c) => JSON.parse(String(c[0])) as { action: string });
      expect(calls.some((c) => c.action === "backup:restore-full")).toBe(true);
    });
  });
});
