export interface Totals {
  frames: number;
  tells: number;
  rejected: number;
  pushes: number;
  pushFailures: number;
  installs: number;
  devices: number;
}

export interface Hour {
  start: number;
  frames: number;
  tells: number;
  rejected: number;
  pushes: number;
  pushFailures: number;
}

export interface Stats {
  updatedAt: number;
  hour: Totals;
  day: Totals;
  week: Totals;
  hourly: Hour[];
}

export type StatsResult = { kind: "ok"; stats: Stats } | { kind: "off" } | { kind: "rateLimited" } | { kind: "error" };

export const HOUR = 60 * 60 * 1000;

export const PERIODS = [
  { key: "hour", label: "Last hour" },
  { key: "day", label: "24 hours" },
  { key: "week", label: "7 days" },
] as const;

export interface Metric {
  key: keyof Totals;
  label: string;
  hint?: string;
}

export const METRIC_GROUPS: { title: string; metrics: Metric[] }[] = [
  {
    title: "Relay traffic",
    metrics: [
      { key: "frames", label: "Messages relayed", hint: "Chat messages, both directions" },
      { key: "tells", label: "Tells relayed", hint: "Tells between friends" },
      { key: "rejected", label: "Rejected", hint: "Refused for rate limits or bad frames" },
    ],
  },
  {
    title: "Push notifications",
    metrics: [
      { key: "pushes", label: "Pushes sent" },
      { key: "pushFailures", label: "Push failures", hint: "Failed or skipped" },
    ],
  },
  {
    title: "Active clients",
    metrics: [
      { key: "installs", label: "Game clients" },
      { key: "devices", label: "Phones" },
    ],
  },
];

export const CHART_SERIES = [
  { key: "frames", label: "Messages" },
  { key: "tells", label: "Tells" },
  { key: "pushes", label: "Pushes" },
] as const;

function isStats(body: unknown): body is Stats {
  const stats = body as Stats | null;
  return typeof stats?.updatedAt === "number" && !!stats.hour && !!stats.day && !!stats.week && Array.isArray(stats.hourly) && stats.hourly.length > 1;
}

export function statsResult(status: number, body: unknown): StatsResult {
  if (status === 200 && isStats(body)) return { kind: "ok", stats: body };
  if (status === 404 && (body as { error?: unknown } | null)?.error === "statsDisabled") return { kind: "off" };
  if (status === 429) return { kind: "rateLimited" };
  return { kind: "error" };
}

export async function fetchStats(): Promise<StatsResult> {
  try {
    const response = await fetch("/api/stats", { cache: "no-cache" });
    const body = await response.json().catch(() => null);
    return statsResult(response.status, body);
  } catch {
    return { kind: "error" };
  }
}

export function formatCount(n: number, locale?: string): string {
  if (n < 10_000) return new Intl.NumberFormat(locale).format(n);
  return new Intl.NumberFormat(locale, { notation: "compact", maximumFractionDigits: 1 }).format(n);
}

export function clock(ts: number, locale?: string): string {
  return new Date(ts).toLocaleTimeString(locale, { hour: "2-digit", minute: "2-digit" });
}

export function hourStart(start: number, locale?: string): string {
  const day = new Date(start).toLocaleDateString(locale, { weekday: "short", day: "numeric", month: "short" });
  return `${day}, ${clock(start, locale)}`;
}

export function hourLabel(start: number, locale?: string): string {
  return `${hourStart(start, locale)}-${clock(start + HOUR, locale)}`;
}

// Rounds up to 1, 2 or 5 times a power of ten so the top gridline lands on a clean number.
export function niceMax(n: number): number {
  if (n <= 1) return 1;
  const power = 10 ** Math.floor(Math.log10(n));
  const step = [1, 2, 5, 10].find((s) => s * power >= n)!;
  return step * power;
}

export interface DaySpan {
  from: number;
  to: number;
  label: string;
}

// Splits the hours into local calendar days; the first and last are usually partial.
export function daySpans(starts: number[], locale?: string): DaySpan[] {
  const spans: DaySpan[] = [];
  starts.forEach((start, i) => {
    const date = new Date(start);
    const last = spans.at(-1);
    if (last && new Date(starts[last.from]).toDateString() === date.toDateString()) last.to = i + 1;
    else spans.push({ from: i, to: i + 1, label: date.toLocaleDateString(locale, { weekday: "short" }) });
  });
  return spans;
}

export function nearestIndex(x: number, width: number, count: number): number {
  if (count < 2 || width <= 0) return 0;
  return Math.min(count - 1, Math.max(0, Math.round((x / width) * (count - 1))));
}

const round = (v: number) => Math.round(v * 10) / 10;

export function seriesPaths(values: number[], max: number, box: { left: number; top: number; width: number; height: number }) {
  const step = box.width / Math.max(1, values.length - 1);
  const bottom = box.top + box.height;
  const points = values.map((v, i) => `${round(box.left + i * step)},${round(bottom - (Math.min(v, max) / max) * box.height)}`);
  const line = `M${points.join("L")}`;
  const area = `${line}L${round(box.left + (values.length - 1) * step)},${bottom}L${box.left},${bottom}Z`;
  return { line, area };
}
