export interface BatchBackupCapability {
  supportsBackup: boolean;
  backupType: string;
  backupDescription: string;
  backupScope: string;
  restoreSupported: boolean;
  requiresElevation: boolean;
  requiresRestart: boolean;
  verificationMethod: string;
  backupLocation: string;
  backupStorageWritable: boolean;
  totalSelectedCount: number;
  backupSupportedCount: number;
  backupUnsupportedCount: number;
  deduplicatedTargetCount: number;
  supportedOperationIds: string[];
  unsupportedOperationIds: string[];
  policyMessage: string;
}

function readBool(obj: Record<string, unknown>, camel: string, pascal: string): boolean {
  const v = obj[camel] ?? obj[pascal];
  return v === true;
}

function readStr(obj: Record<string, unknown>, camel: string, pascal: string, fallback = ""): string {
  const v = obj[camel] ?? obj[pascal];
  return typeof v === "string" ? v : fallback;
}

function readNum(obj: Record<string, unknown>, camel: string, pascal: string): number {
  const v = obj[camel] ?? obj[pascal];
  return typeof v === "number" && Number.isFinite(v) ? v : 0;
}

function readStrArr(obj: Record<string, unknown>, camel: string, pascal: string): string[] {
  const v = obj[camel] ?? obj[pascal];
  return Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : [];
}

/**
 * Normalizes backend `backup:resolve-capabilities` response (camelCase or PascalCase)
 * into a single strictly typed contract.
 */
export function normalizeBackupCapability(raw: unknown): BatchBackupCapability | null {
  if (!raw || typeof raw !== "object") return null;
  const obj = raw as Record<string, unknown>;
  if (!("supportsBackup" in obj) && !("SupportsBackup" in obj)) return null;

  return {
    supportsBackup: readBool(obj, "supportsBackup", "SupportsBackup"),
    backupType: readStr(obj, "backupType", "BackupType", "None"),
    backupDescription: readStr(obj, "backupDescription", "BackupDescription"),
    backupScope: readStr(obj, "backupScope", "BackupScope", "None"),
    restoreSupported: readBool(obj, "restoreSupported", "RestoreSupported"),
    requiresElevation: readBool(obj, "requiresElevation", "RequiresElevation"),
    requiresRestart: readBool(obj, "requiresRestart", "RequiresRestart"),
    verificationMethod: readStr(obj, "verificationMethod", "VerificationMethod", "None"),
    backupLocation: readStr(obj, "backupLocation", "BackupLocation"),
    backupStorageWritable: readBool(obj, "backupStorageWritable", "BackupStorageWritable"),
    totalSelectedCount: readNum(obj, "totalSelectedCount", "TotalSelectedCount"),
    backupSupportedCount: readNum(obj, "backupSupportedCount", "BackupSupportedCount"),
    backupUnsupportedCount: readNum(obj, "backupUnsupportedCount", "BackupUnsupportedCount"),
    deduplicatedTargetCount: readNum(obj, "deduplicatedTargetCount", "DeduplicatedTargetCount"),
    supportedOperationIds: readStrArr(obj, "supportedOperationIds", "SupportedOperationIds"),
    unsupportedOperationIds: readStrArr(obj, "unsupportedOperationIds", "UnsupportedOperationIds"),
    policyMessage: readStr(obj, "policyMessage", "PolicyMessage"),
  };
}
