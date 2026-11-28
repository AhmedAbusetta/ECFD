"use client";

import React, { useEffect, useState } from "react";

const BACKEND_URL = process.env.NEXT_PUBLIC_BACKEND_URL || "http://localhost:5000";

interface SystemStatus {
  mode: "REAL" | "RULES_ONLY" | "DEMO";
  speechToText: string;
  rules: string;
  analyst: string;
  voiceCheck: string;
  telephony: string;
  warnings: string[];
}

/**
 * Says plainly when the backend is NOT running ECFD's real AI (demo stubs, or the analyst not connected),
 * so a test in that state is never mistaken for how ECFD judges calls. Silent when everything is real.
 */
export function SystemStatusBanner() {
  const [status, setStatus] = useState<SystemStatus | null>(null);
  const [unreachable, setUnreachable] = useState(false);

  useEffect(() => {
    let stop = false;
    const load = () =>
      fetch(`${BACKEND_URL}/api/status`)
        .then((r) => (r.ok ? r.json() : Promise.reject()))
        .then((s: SystemStatus) => {
          if (!stop) {
            setStatus(s);
            setUnreachable(false);
          }
        })
        .catch(() => !stop && setUnreachable(true));
    load();
    const timer = setInterval(load, 15000);
    return () => {
      stop = true;
      clearInterval(timer);
    };
  }, []);

  if (unreachable) {
    return (
      <div className="border-b border-warn-line bg-warn-soft px-8 py-2 text-center text-sm text-warn">
        Backend not reachable at {BACKEND_URL}. Start the backend to see live calls.
      </div>
    );
  }
  if (!status || (status.mode === "REAL" && status.warnings.length === 0)) {
    return null;
  }

  const demo = status.mode === "DEMO";
  const title = demo
    ? "DEMO MODE: not ECFD's AI"
    : status.mode === "RULES_ONLY"
      ? "AI analyst OFF: rules only"
      : "Running with limits";
  return (
    <div
      role="alert"
      className={`border-b px-8 py-3 text-sm ${demo ? "border-danger-line bg-danger-soft text-danger" : "border-warn-line bg-warn-soft text-warn"}`}
    >
      <div className="mx-auto max-w-[1100px]">
        <p className="font-semibold">{title}</p>
        {status.warnings.map((w) => (
          <p key={w} className="mt-1 text-ink">{w}</p>
        ))}
        <p className="mt-1 text-xs text-muted">
          Speech-to-text: {status.speechToText} · Rules: {status.rules} · Analyst: {status.analyst} · Voice check:{" "}
          {status.voiceCheck} · Telephony: {status.telephony}
        </p>
      </div>
    </div>
  );
}
