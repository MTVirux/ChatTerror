import { useCallback, useEffect, useState } from "preact/hooks";
import { HourlyChart } from "./HourlyChart";
import { CHART_SERIES, METRIC_GROUPS, PERIODS, clock, fetchStats, formatCount, hourStart, type Hour, type Metric, type Stats } from "./stats";

const REFRESH_MS = 5 * 60 * 1000;

type Problem = "off" | "rateLimited" | "error";

const PROBLEM_TEXT: Record<Problem, string> = {
  off: "Stats are turned off on this relay.",
  rateLimited: "Too many requests. Try again in a minute.",
  error: "Couldn't load stats. Check your connection and try again.",
};

function useStats() {
  const [stats, setStats] = useState<Stats | null>(null);
  const [problem, setProblem] = useState<Problem | null>(null);
  const [loading, setLoading] = useState(true);

  const load = useCallback(async () => {
    setLoading(true);
    const result = await fetchStats();
    setLoading(false);
    if (result.kind === "ok") {
      setStats(result.stats);
      setProblem(null);
    } else {
      setProblem(result.kind);
      if (result.kind === "off") setStats(null);
    }
  }, []);

  useEffect(() => {
    load();
    const timer = setInterval(load, REFRESH_MS);
    return () => clearInterval(timer);
  }, [load]);

  return { stats, problem, loading, load };
}

function Tile({ metric, stats }: { metric: Metric; stats: Stats }) {
  return (
    <div class="tile">
      <h3>{metric.label}</h3>
      {metric.hint && <p class="tile-hint">{metric.hint}</p>}
      <dl class="tile-values">
        {PERIODS.map((period) => {
          const value = stats[period.key][metric.key];
          return (
            <div key={period.key}>
              <dt>{period.label}</dt>
              <dd title={value >= 10_000 ? value.toLocaleString() : undefined}>{formatCount(value)}</dd>
            </div>
          );
        })}
      </dl>
    </div>
  );
}

function HourlyTable({ hourly }: { hourly: Hour[] }) {
  return (
    <details class="hourly-table">
      <summary>Show as table</summary>
      <table>
        <thead>
          <tr>
            <th scope="col">Hour</th>
            {CHART_SERIES.map((s) => (
              <th key={s.key} scope="col">{s.label}</th>
            ))}
          </tr>
        </thead>
        <tbody>
          {[...hourly].reverse().map((h) => (
            <tr key={h.start}>
              <th scope="row">{hourStart(h.start)}</th>
              {CHART_SERIES.map((s) => (
                <td key={s.key}>{h[s.key].toLocaleString()}</td>
              ))}
            </tr>
          ))}
        </tbody>
      </table>
    </details>
  );
}

export function StatsPage() {
  const { stats, problem, loading, load } = useStats();

  return (
    <div class="stats">
      <header class="stats-head">
        <h1>ChatTerror stats</h1>
        {stats ? <p>As of {clock(stats.updatedAt)} · Numbers update every hour</p> : loading && <p>Loading...</p>}
      </header>

      <main>
        {!stats && problem && (
          <div class="stats-message" role={problem === "off" ? undefined : "alert"}>
            <p>{PROBLEM_TEXT[problem]}</p>
            {problem !== "off" && (
              <button class="stats-retry" onClick={load} disabled={loading}>{loading ? "Retrying..." : "Try again"}</button>
            )}
          </div>
        )}

        {stats && (
          <>
            {problem && <p class="stats-stale">Couldn't refresh. These numbers may be out of date.</p>}
            {METRIC_GROUPS.map((group) => (
              <section key={group.title} class="stats-section">
                <h2 class="stats-label">{group.title}</h2>
                <div class="tiles">
                  {group.metrics.map((metric) => (
                    <Tile key={metric.key} metric={metric} stats={stats} />
                  ))}
                </div>
              </section>
            ))}
            <section class="stats-section">
              <h2 class="stats-label">Last 7 days, per hour</h2>
              <div class="card">
                <HourlyChart hourly={stats.hourly} />
              </div>
              <HourlyTable hourly={stats.hourly} />
            </section>
          </>
        )}
      </main>

      <footer class="stats-foot">Counts only. No messages, names or ids are recorded.</footer>
    </div>
  );
}
