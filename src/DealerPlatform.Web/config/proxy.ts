// The dev server's proxy to the API, kept free of Vite imports so it can be unit-tested (config/proxy.test.ts).

/** The API's reserved first path segments (SpaHosting.ReservedPrefixes on the server). */
export const serverSegments = ["api", "ops", "openapi", "intake", "webhooks", "u", "health", "hubs"] as const;

// The segments are lowercase ASCII; each letter becomes a class matching either case, since Vite gives the RegExp no flags.
const anyCase = (segment: string) => segment.replace(/[a-z]/g, (c) => `[${c}${c.toUpperCase()}]`);

/**
 * A Vite proxy key (a `^`-prefixed key is tested with `new RegExp(key).test(req.url)`, without flags) matching the same paths the server
 * treats as its own: leading slashes or backslashes skipped, the first segment compared in any case, and that segment ending at `/`, `\`,
 * `%`, the query, the fragment or the end. So `/api`, `/API/x`, `/api%2Fx` and `//api/x` go to the API; `/apiary` is the app.
 */
export const serverPathPattern = `^[/\\\\]*(?:${serverSegments.map(anyCase).join("|")})(?:[/\\\\?#%]|$)`;

// `URL.hostname` keeps the brackets of an IPv6 address: the loopback address is "[::1]".
const loopbackHosts = new Set(["localhost", "127.0.0.1", "[::1]"]);

export interface ApiProxyOptions {
  target: string;
  secure: boolean;
  changeOrigin: false;
  ws: true;
}

/**
 * Proxy options for an API origin. Certificate checks are skipped only for a loopback host (the API's local development certificate);
 * any other host is verified, since the proxy carries operator credentials and __Host- cookies.
 */
export function apiProxyOptions(apiOrigin: string): ApiProxyOptions {
  let url: URL;
  try {
    url = new URL(apiOrigin);
  } catch {
    throw new Error(`The API origin "${apiOrigin}" is not a URL. Set it as https://host:port.`);
  }
  if (url.protocol !== "https:" && url.protocol !== "http:") {
    throw new Error(`The API origin "${apiOrigin}" must use https or http. Set it as https://host:port.`);
  }

  return {
    target: apiOrigin,
    secure: !loopbackHosts.has(url.hostname),
    // Keep the browser's Host, so the API sees the dev server's origin and its __Host- cookies bind to it.
    changeOrigin: false,
    ws: true,
  };
}
