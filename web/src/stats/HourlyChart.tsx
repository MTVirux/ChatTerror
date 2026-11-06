import { useLayoutEffect, useRef, useState } from "preact/hooks";
import { CHART_SERIES, daySpans, formatCount, hourLabel, nearestIndex, niceMax, seriesPaths, type Hour } from "./stats";

const GUTTER = 36;
const RIGHT = 4;
const TITLE = 26;
const PLOT = 64;
const GAP = 16;
const AXIS = 24;
const MIN_DAY_LABEL = 32;
const PANEL = TITLE + PLOT + GAP;
const HEIGHT = CHART_SERIES.length * PANEL - GAP + AXIS;

// Crisp 1px lines need half-pixel positions.
const crisp = (v: number) => Math.round(v) + 0.5;

export function HourlyChart({ hourly }: { hourly: Hour[] }) {
  const wrap = useRef<HTMLDivElement>(null);
  const [width, setWidth] = useState(0);
  const [picked, setPicked] = useState<number | null>(null);

  useLayoutEffect(() => {
    const el = wrap.current!;
    const measure = () => setWidth(el.clientWidth);
    const observer = new ResizeObserver(measure);
    observer.observe(el);
    measure();
    return () => observer.disconnect();
  }, []);

  const count = hourly.length;
  const index = Math.min(picked ?? count - 1, count - 1);
  const hour = hourly[index];
  const right = width - RIGHT;
  const plotWidth = Math.max(0, right - GUTTER);
  const x = (i: number) => GUTTER + (plotWidth * i) / (count - 1);
  const days = daySpans(hourly.map((h) => h.start));
  const label = hourLabel(hour.start);

  function pick(event: PointerEvent) {
    const rect = (event.currentTarget as HTMLElement).getBoundingClientRect();
    setPicked(nearestIndex(event.clientX - rect.left - GUTTER, plotWidth, count));
  }

  function onKeyDown(event: KeyboardEvent) {
    const moves: Record<string, number> = { ArrowLeft: index - 1, ArrowRight: index + 1, Home: 0, End: count - 1 };
    if (!(event.key in moves)) return;
    event.preventDefault();
    setPicked(Math.min(count - 1, Math.max(0, moves[event.key])));
  }

  return (
    <div class="chart">
      <p class="chart-time" aria-hidden="true">{label}</p>
      <p class="sr-only" aria-live="polite">
        {`${label}: ${CHART_SERIES.map((s) => `${hour[s.key].toLocaleString()} ${s.label.toLowerCase()}`).join(", ")}`}
      </p>
      <div
        ref={wrap}
        class="chart-plot"
        tabIndex={0}
        role="group"
        aria-label="Messages, tells and pushes per hour. Use the arrow keys to move between hours."
        onPointerDown={pick}
        onPointerMove={pick}
        onPointerLeave={(e) => {
          if (e.pointerType === "mouse") setPicked(null);
        }}
        onKeyDown={onKeyDown}
      >
        <svg width={width} height={HEIGHT} aria-hidden="true">
          {width > 0 &&
            CHART_SERIES.map((s, p) => {
              const values = hourly.map((h) => h[s.key]);
              const max = niceMax(Math.max(...values));
              const top = p * PANEL + TITLE;
              const bottom = top + PLOT;
              const { line, area } = seriesPaths(values, max, { left: GUTTER, top, width: plotWidth, height: PLOT });
              return (
                <g key={s.key}>
                  <text class="panel-name" x={0} y={top - 10}>{s.label}</text>
                  <text class="panel-value" x={right} y={top - 10} text-anchor="end">{formatCount(hour[s.key])}</text>
                  <line class="grid" x1={GUTTER} x2={right} y1={crisp(top)} y2={crisp(top)} />
                  {days.slice(1).map((d) => (
                    <line key={d.from} class="grid" x1={crisp(x(d.from))} x2={crisp(x(d.from))} y1={top} y2={bottom} />
                  ))}
                  <line class="baseline" x1={GUTTER} x2={right} y1={crisp(bottom - 1)} y2={crisp(bottom - 1)} />
                  <text class="tick" x={GUTTER - 6} y={top + 4} text-anchor="end">{formatCount(max)}</text>
                  <text class="tick" x={GUTTER - 6} y={bottom} text-anchor="end">0</text>
                  <path class="area" d={area} />
                  <path class="line" d={line} />
                  {picked !== null && <line class="cross" x1={x(index)} x2={x(index)} y1={top} y2={bottom} />}
                  <circle class="dot" cx={x(index)} cy={bottom - (Math.min(hour[s.key], max) / max) * PLOT} r={4} />
                </g>
              );
            })}
          {width > 0 &&
            days.map((d) => {
              const from = x(d.from);
              const to = x(Math.min(d.to, count - 1));
              if (to - from < MIN_DAY_LABEL) return null;
              return (
                <text key={d.from} class="tick" x={(from + to) / 2} y={HEIGHT - 6} text-anchor="middle">{d.label}</text>
              );
            })}
        </svg>
      </div>
    </div>
  );
}
