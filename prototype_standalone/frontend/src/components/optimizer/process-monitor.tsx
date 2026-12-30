import { useCallback, useEffect, useRef, useState } from "react";
import { useDemo } from "./engine";
import { metricOperation } from "./shared";
import { FIXED_PROCESS_SCAN_INTERVAL_SECONDS, scanSchedule } from "@/lib/demo";

export const processScan = metricOperation("process-scan", "Scan processes");

/** The one scheduled-scan timer (fixed 60-second interval). */
export function useProcessMonitor() {
  const { state, update, jobs } = useDemo();
  const { enabled } = scanSchedule(state);
  const interval = FIXED_PROCESS_SCAN_INTERVAL_SECONDS;
  const [next, setNext] = useState("");
  const scanning = useRef(false);
  scanning.current = jobs["process-scan"]?.status === "running";
  const markScanned = useCallback(
    () => update((s) => ({ ...s, lastProcessScan: new Date().toISOString() })),
    [update],
  );
  useEffect(() => {
    if (!enabled) {
      setNext("");
      return;
    }
    const schedule = () => setNext(new Date(Date.now() + interval * 1000).toISOString());
    schedule();
    const timer = setInterval(() => {
      // A manual scan already in progress stands in for this one.
      if (!scanning.current) markScanned();
      schedule();
    }, interval * 1000);
    return () => clearInterval(timer);
  }, [enabled, interval, markScanned]);
  return { enabled, interval, next, last: state.lastProcessScan, markScanned };
}
