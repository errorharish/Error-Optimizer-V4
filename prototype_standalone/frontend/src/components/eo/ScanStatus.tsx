// Shared dashboard scan indicators (V3 Dashboard + V4 Performance Center): one scanning line
// and one data-source badge, so both dashboards show scans the same way.
import { Badge } from "./kit";
import type { SystemScan } from "./useSystemScan";
import { StatusIndicator } from "./StatusIndicator";

export function ScanStatusLine({ scan }: { scan: SystemScan }) {
  if (scan.phase === "scanning") {
    return (
      <StatusIndicator tone="warn" label="Scan" active live title={scan.progress > 0 ? `${scan.stage} · ${Math.round(scan.progress)}%` : scan.stage}>Scanning</StatusIndicator>
    );
  }
  if (scan.phase === "error") {
    return (
      <StatusIndicator tone="err" label="Scan" live title={scan.error ?? undefined}>Failed</StatusIndicator>
    );
  }
  return <StatusIndicator tone={scan.result ? "pos" : "muted"} label="Scan">{scan.result ? "Scanned" : "Not Scanned"}</StatusIndicator>;
}

export function ScanSourceBadge({ scan }: { scan: SystemScan }) {
  if (scan.result?.source === "native") return <Badge tone="success">MEASURED</Badge>;
  return null;
}
