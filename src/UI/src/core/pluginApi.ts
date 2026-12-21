/**
 * Transport to the Autotask PSA plugin backend.
 *
 * All plugin endpoints are proxied by the VSPC UI at /plugins/{pluginId}/, and the signed-in
 * portal user's access token always travels in a custom header that the plugin service
 * validates against VSPC (GET /users/me as the user).
 *
 * How VSPC itself treats the request differs by version, and both refusals are a 403 from VSPC
 * (the plugin service answers 401, never 403):
 *  - 9.2/9.3 refuse plugin requests that carry an Authorization header.
 *  - 9.4 forwards an operation only for an authenticated portal user, unless api.yml marks it
 *    x-allow-anonymous. It accepts requests made the way the portal's own client makes them:
 *    Authorization bearer plus X-Ui-Request (see the SDK's transport-config.ts), sent to the
 *    plugin path exactly as VSPC serves the page. VSPC then adds X-User-Uid for the plugin.
 * The first VSPC 403 switches to the portal form once; the form that works is kept.
 */

const PLUGIN_ID = process.env.PLUGIN_ID as string;
const TOKEN_HEADER = 'X-Vspc-Access-Token';

/**
 * The plugin path exactly as VSPC serves this page: 9.4 opens it at /plugins/<lower-case id>/,
 * while the build-time id is upper case. Falls back to the build-time id elsewhere (dev server).
 */
const PAGE_BASE = ((): string | undefined => {
    const match = /^\/plugins\/([^/]+)/i.exec(window.location.pathname);
    return match && match[1].replace(/-/g, '').toLowerCase() === PLUGIN_ID.toLowerCase()
        ? `/plugins/${match[1]}`
        : undefined;
})();
const API_BASE = PAGE_BASE ?? `/plugins/${PLUGIN_ID}`;

let cachedToken: string | undefined;
// undefined until a response tells which form this VSPC accepts.
let sendPortalForm: boolean | undefined;

const jwtRe = /^eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*$/;

function tokenExpiry(token: string): number {
    try {
        const payload = JSON.parse(atob(token.split('.')[1].replace(/-/g, '+').replace(/_/g, '/')));
        return payload.exp || 0;
    } catch {
        return 0;
    }
}

/**
 * Where the portal keeps its OAuth state: `veeam-vspc/general/token` on VSPC 9.4,
 * `VeeamVspc/General/Token` before (see the SDK template's main.tsx).
 */
const TOKEN_KEYS = ['veeam-vspc/general/token', 'VeeamVspc/General/Token'];

function readCanonicalToken(): string {
    for (const key of TOKEN_KEYS) {
        try {
            const raw = window.localStorage.getItem(key);
            if (!raw) continue;
            const parsed = JSON.parse(raw);
            const token = typeof parsed?.access_token === 'string' ? parsed.access_token.trim() : '';
            if (jwtRe.test(token) && tokenExpiry(token) > Date.now() / 1000) return token;
        } catch { /* try the next key */ }
    }
    return '';
}

/** Fallback: scan web storage for any live JWT (prefer the shortest-lived = access token). */
function scanForToken(): string {
    const candidates: string[] = [];
    const collect = (value: unknown): void => {
        if (typeof value === 'string' && jwtRe.test(value.trim())) candidates.push(value.trim());
    };
    for (const store of [window.localStorage, window.sessionStorage]) {
        let length = 0;
        try { length = store.length; } catch { continue; }
        for (let i = 0; i < length; i++) {
            let raw: string | null = null;
            try { raw = store.getItem(store.key(i) as string); } catch { continue; }
            if (!raw || !raw.includes('eyJ')) continue;
            collect(raw);
            try {
                const stack: unknown[] = [JSON.parse(raw)];
                while (stack.length) {
                    const cur = stack.pop();
                    if (typeof cur === 'string') collect(cur);
                    else if (cur && typeof cur === 'object') Object.values(cur).forEach(v => stack.push(v));
                }
            } catch { /* not JSON */ }
        }
    }
    const now = Date.now() / 1000;
    const live = candidates
        .map(token => ({ token, exp: tokenExpiry(token) }))
        .filter(x => x.exp > now)
        .sort((a, b) => a.exp - b.exp);
    return live.length ? live[0].token : '';
}

export function refreshPluginToken(): void {
    cachedToken = readCanonicalToken() || scanForToken();
}

export class PluginApiError extends Error {
    constructor(public readonly status: number, message: string) {
        super(message);
    }
}

/** Headers of the given form: the plugin's own token header, plus the portal client's headers. */
function headersFor(portalForm: boolean): Record<string, string> {
    return {
        'Content-Type': 'application/json',
        ...(cachedToken ? { [TOKEN_HEADER]: cachedToken } : {}),
        ...(portalForm ? { Accept: 'application/json', 'X-Ui-Request': 'true' } : {}),
        ...(portalForm && cachedToken ? { Authorization: `Bearer ${cachedToken}` } : {}),
    };
}

export async function pluginApi<T = unknown>(
    path: string,
    options: { method?: string; body?: unknown } = {},
): Promise<T> {
    if (cachedToken === undefined) refreshPluginToken();

    const method = options.method || (options.body !== undefined ? 'POST' : 'GET');
    const body = options.body !== undefined ? JSON.stringify(options.body) : undefined;
    const send = (portalForm: boolean): Promise<Response> => fetch(API_BASE + path, {
        method, body, credentials: 'same-origin', headers: headersFor(portalForm),
    });

    let res = await send(sendPortalForm === true);
    if (sendPortalForm === undefined) {
        if (res.status === 403) {
            // VSPC itself refused the request (see the header comment): try the portal form once.
            const other = await send(true);
            if (other.status !== 403) {
                sendPortalForm = true;
                res = other;
            }
        } else if (res.ok) {
            sendPortalForm = false; // got through without a bearer, as on 9.2/9.3
        }
        // Both refused (e.g. no token found yet): decide again on the next call.
    }
    if (res.status === 401 || res.status === 403) {
        // Token may have rotated — rescan once and retry.
        refreshPluginToken();
        res = await send(sendPortalForm === true);
    }

    let data: any = {};
    try { data = await res.json(); } catch { /* empty body */ }
    if (!res.ok) {
        throw new PluginApiError(res.status, data.message || data.error || `${res.status} ${res.statusText}`);
    }
    return data as T;
}
