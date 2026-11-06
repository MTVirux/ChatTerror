export function referencedAssets(html: string): string[] {
  return [...html.matchAll(/(?:src|href)="(\/assets\/[^"]+)"/g)].map((m) => m[1]);
}

// Pages with their own index.html that the app shell must not stand in for.
export function isStandalonePage(path: string): boolean {
  return path === "/stats" || path.startsWith("/stats/");
}

export function staleAssets(cachedPaths: string[], html: string): string[] {
  const current = new Set(referencedAssets(html));
  return cachedPaths.filter((path) => path.startsWith("/assets/") && !current.has(path));
}
