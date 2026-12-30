# ERROR OPTIMIZER V4

A twelve-page Windows optimization workspace built with React and TanStack Start.

## Frontend prototype

This is a frontend-only prototype. Every page is interactive, and every reading, inventory,
scan and optimization is simulated: no backend, no native Windows or emulator access, and
nothing on the PC is read or changed. Simulated values are labelled as demo or prototype
data and are never measurements of the real system.

- The pages, features and layout are those of the original imported source; nothing beyond its
  scope is added.
- `src/lib/demo.ts` holds the prototype data and operation validation, so pages stay consistent.
- `src/components/optimizer/engine.tsx` holds the shared state and the simulation engine:
  validation, progress, completion, failure, confirmation dialogs for medium and high-risk
  operations, automatic recovery records and the activity log.
- Prototype state and preferences persist in `localStorage` (`error-optimizer-demo-v4`);
  Settings → Reset Demo Data clears them.

A future backend replaces `src/lib/demo.ts` and the engine's `execute` step without
changing the page components.

The application opens directly to Dashboard without activation, verification or onboarding.
License Details and Check for Updates remain informational, demo-only controls in Settings.
Only genuine optimization buttons show in-button progress; tools, scans, refreshes, backups,
restores and emulator connections show action-specific feedback instead.

## Development

```sh
bun install
bun run dev
bun run build
oj typecheck -b --noEmit
bun run test --maxWorkers=2
```
