// Keep sessions in the runner across Playwright worker restarts. Refresh on
// demand with room for a full three-minute scenario before the 15-minute limit.
// Do not write cookies, bearer tokens or PINs to the evidence directory.
const reuseWindowMs = 11 * 60 * 1000;

export function createLiveSessionProvider(origin, env, send = fetch, now = Date.now) {
  const base = new URL(origin);
  if (base.origin !== origin || base.protocol !== 'http:' || base.hostname !== '127.0.0.1' || !base.port) {
    throw new Error('Disposable sessions require the isolated Web loopback origin.');
  }

  async function signIn(role) {
    const username = env[`PTDOC_UI_QA_${role}_USERNAME`];
    const pin = env[`PTDOC_UI_QA_${role}_PIN`] ?? env.PTDOC_UI_QA_PIN;
    if (!username || !pin) throw new Error(`Missing local ${role} fixture.`);
    const web = await send(new URL('/auth/login', base), {
      method: 'POST', redirect: 'manual',
      body: new URLSearchParams({ username, pin, returnUrl: '/' })
    });
    const location = web.headers.get('location');
    if (web.status === 429 || location?.startsWith('/login?auth_rate_limited=1')) {
      throw new Error('Local sign-in is rate limited. Wait for the sign-in window to reset.');
    }
    if (![302, 303].includes(web.status) || location !== '/') {
      throw new Error(`Local ${role} Web sign-in did not complete (HTTP ${web.status}).`);
    }
    const cookies = web.headers.getSetCookie().flatMap(header => {
      const pair = header.split(';', 1)[0];
      const split = pair.indexOf('=');
      if (split < 1 || split === pair.length - 1) return [];
      return [{
        name: pair.slice(0, split), value: pair.slice(split + 1), url: origin + '/',
        httpOnly: /;\s*httponly\b/i.test(header), secure: false
      }];
    });
    if (!cookies.length) throw new Error(`Local ${role} Web sign-in returned no session.`);

    const api = await send(new URL('/api/v1/auth/pin-login', base), {
      method: 'POST', redirect: 'manual', headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ username, pin })
    });
    if (api.status !== 200) throw new Error(`Local ${role} API sign-in failed (HTTP ${api.status}).`);
    const body = await api.json();
    if (body.status !== 'Success' || body.role?.toUpperCase() !== role || !body.token || body.challengeToken) {
      throw new Error(`Local ${role} API sign-in did not complete with the expected role.`);
    }
    return { cookies, token: body.token };
  }

  const sessions = new Map();
  return async editor => {
    if (!['pt', 'admin', 'secondAdmin'].includes(editor)) throw new Error('Unknown local editor.');
    const start = now();
    let entry = sessions.get(editor);
    if (!entry || start < entry.start || start - entry.start >= reuseWindowMs) {
      entry = { start, pending: signIn(editor === 'pt' ? 'PT' : 'ADMIN') };
      sessions.set(editor, entry);
    }
    try {
      return { origin, ...await entry.pending };
    } catch (error) {
      if (sessions.get(editor) === entry) sessions.delete(editor);
      throw error;
    }
  };
}
