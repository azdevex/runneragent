// The agent side of the Azure DevOps agent protocol, run inside the coordinator (WebCrypto only).
// Calls mirror the stock agent: AddAgent, oauth2 token with a JWT client assertion, CreateAgentSession,
// GetAgentMessage (long poll), DeleteAgentMessage, FinishAgentRequest, DeleteAgentSession.
// Nothing here logs: no console output, no message content, no token.

export const b64 = (u: Uint8Array) => { let s = ""; for (const x of u) s += String.fromCharCode(x); return btoa(s); };
export const unb64 = (s: string) => Uint8Array.from(atob(s), (c) => c.charCodeAt(0));
const b64url = (u: Uint8Array) => b64(u).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
const utf8 = (s: string) => new TextEncoder().encode(s);

export interface AgentIdentity { id: number; name: string; clientId: string; authorizationUrl: string; jwk: JsonWebKey }

/** RSA key pair for one synthetic agent. The JWK (private) is what gets stored, encrypted. */
export async function newKey(): Promise<{ jwk: JsonWebKey; exponent: string; modulus: string }> {
  const kp = await crypto.subtle.generateKey({ name: "RSASSA-PKCS1-v1_5", modulusLength: 2048, publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" }, true, ["sign", "verify"]) as CryptoKeyPair;
  const jwk = await crypto.subtle.exportKey("jwk", kp.privateKey);
  const std = (s: string) => b64(unb64(s.replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(s.length / 4) * 4, "=")));
  return { jwk, exponent: std(jwk.e!), modulus: std(jwk.n!) };
}
const clean = (jwk: JsonWebKey): JsonWebKey => { const { alg, key_ops, ext, ...rest } = jwk as any; return rest; };

/** RFC 7523 client assertion the agent sends to the authorization url. */
export async function clientAssertion(id: AgentIdentity): Promise<string> {
  const key = await crypto.subtle.importKey("jwk", clean(id.jwk), { name: "RSASSA-PKCS1-v1_5", hash: "SHA-256" }, false, ["sign"]);
  const now = Math.floor(Date.now() / 1000);
  const head = b64url(utf8(JSON.stringify({ alg: "RS256", typ: "JWT" })));
  const body = b64url(utf8(JSON.stringify({ iss: id.clientId, sub: id.clientId, aud: id.authorizationUrl, nbf: now - 30, exp: now + 300, jti: crypto.randomUUID() })));
  const sig = new Uint8Array(await crypto.subtle.sign("RSASSA-PKCS1-v1_5", key, utf8(head + "." + body)));
  return head + "." + body + "." + b64url(sig);
}

export async function accessToken(id: AgentIdentity): Promise<{ token: string; expiresAt: number }> {
  const r = await fetch(id.authorizationUrl, {
    method: "POST", headers: { "content-type": "application/x-www-form-urlencoded", accept: "application/json" },
    body: new URLSearchParams({ client_assertion_type: "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", client_assertion: await clientAssertion(id), grant_type: "client_credentials" }),
  });
  if (!r.ok) throw new Error("token " + r.status);
  const j: any = await r.json();
  return { token: j.access_token, expiresAt: Date.now() + (Number(j.expires_in) || 3600) * 1000 - 120_000 };
}

const api = "api-version=7.1";
export const AGENT_VERSION = "4.261.0";

/** Register one agent in the pool with a PAT (needed once). */
export async function registerAgent(org: string, poolId: number, name: string, pat: string): Promise<AgentIdentity> {
  const k = await newKey();
  const r = await fetch(`${org}/_apis/distributedtask/pools/${poolId}/agents?${api}`, {
    method: "POST", headers: { Authorization: "Basic " + btoa(":" + pat), "content-type": "application/json" },
    body: JSON.stringify({ name, version: AGENT_VERSION, osDescription: "Linux", enabled: true, maxParallelism: 1, labels: [], authorization: { publicKey: { exponent: k.exponent, modulus: k.modulus } } }),
  });
  if (!r.ok) throw new Error("register " + r.status);
  const a: any = await r.json();
  return { id: a.id, name, clientId: a.authorization.clientId, authorizationUrl: a.authorization.authorizationUrl, jwk: k.jwk };
}

export interface Session { sessionId: string; aesKey: string }

export async function createSession(org: string, poolId: number, id: AgentIdentity, token: string): Promise<Session> {
  const sessionId = crypto.randomUUID();
  const r = await fetch(`${org}/_apis/distributedtask/pools/${poolId}/sessions?${api}`, {
    method: "POST", headers: { Authorization: "Bearer " + token, "content-type": "application/json" },
    body: JSON.stringify({ sessionId, ownerName: id.name, agent: { id: id.id, name: id.name, version: AGENT_VERSION, osDescription: "Linux", enabled: true }, useFipsEncryption: false }),
  });
  if (r.status === 409) throw new Error("session conflict");
  if (!r.ok) throw new Error("session " + r.status);
  const s: any = await r.json();
  const ek = s.encryptionKey;
  let aes = ek.value as string;
  if (ek.encrypted) {
    const rsa = await crypto.subtle.importKey("jwk", clean(id.jwk), { name: "RSA-OAEP", hash: "SHA-1" }, false, ["decrypt"]);
    aes = b64(new Uint8Array(await crypto.subtle.decrypt({ name: "RSA-OAEP" }, rsa, unb64(ek.value))));
  }
  return { sessionId: s.sessionId, aesKey: aes };
}

export async function deleteSession(org: string, poolId: number, sessionId: string, token: string) {
  try { await fetch(`${org}/_apis/distributedtask/pools/${poolId}/sessions/${sessionId}?${api}`, { method: "DELETE", headers: { Authorization: "Bearer " + token } }); } catch { /* best effort */ }
}

/** Long poll. null on 204/timeout. Throws on auth/session errors (status in message). */
export async function nextMessage(org: string, poolId: number, s: Session, token: string, ms: number): Promise<any | null> {
  try {
    const r = await fetch(`${org}/_apis/distributedtask/pools/${poolId}/messages?sessionId=${s.sessionId}&status=online&runtimeOS=Linux&architecture=X64&${api}`, { headers: { Authorization: "Bearer " + token }, signal: AbortSignal.timeout(ms) });
    if (r.status === 204 || r.status === 202) return null;
    if (!r.ok) throw new Error("poll " + r.status);
    const t = await r.text();
    return t ? JSON.parse(t) : null;
  } catch (e: any) {
    if (e?.name === "TimeoutError" || e?.name === "AbortError") return null;
    throw e;
  }
}

/** AES-CBC (PKCS7) body with the session key; the body may be gzip. Returns the JSON text. */
export async function decryptBody(s: Session, m: any): Promise<string> {
  const iv = m.iV ?? m.IV ?? m.iv;
  if (!iv) return m.body;
  const key = await crypto.subtle.importKey("raw", unb64(s.aesKey), "AES-CBC", false, ["decrypt"]);
  let plain = new Uint8Array(await crypto.subtle.decrypt({ name: "AES-CBC", iv: unb64(iv) }, key, unb64(m.body)));
  if (plain[0] === 0x1f && plain[1] === 0x8b) plain = new Uint8Array(await new Response(new Blob([plain]).stream().pipeThrough(new DecompressionStream("gzip"))).arrayBuffer());
  return new TextDecoder().decode(plain);
}

export async function deleteMessage(org: string, poolId: number, sessionId: string, messageId: number, token: string) {
  const r = await fetch(`${org}/_apis/distributedtask/pools/${poolId}/messages/${messageId}?sessionId=${sessionId}&${api}`, { method: "DELETE", headers: { Authorization: "Bearer " + token } });
  return r.status;
}

/** Finish the agent request at once; the slot is free again. */
export async function finishRequest(org: string, poolId: number, requestId: number, token: string, result = "succeeded") {
  const r = await fetch(`${org}/_apis/distributedtask/pools/${poolId}/jobrequests/${requestId}?lockToken=00000000-0000-0000-0000-000000000000&${api}`, {
    method: "PATCH", headers: { Authorization: "Bearer " + token, "content-type": "application/json" },
    body: JSON.stringify({ requestId, finishTime: new Date().toISOString(), result }),
  });
  return r.status;
}

/** AES-GCM storage of what the coordinator keeps, with a key derived from a Worker secret. */
async function storeKey(secret: string) { return crypto.subtle.importKey("raw", await crypto.subtle.digest("SHA-256", utf8(secret)), "AES-GCM", false, ["encrypt", "decrypt"]); }
export async function seal(secret: string, text: string): Promise<string> {
  const iv = crypto.getRandomValues(new Uint8Array(12));
  const ct = new Uint8Array(await crypto.subtle.encrypt({ name: "AES-GCM", iv }, await storeKey(secret), utf8(text)));
  return b64(iv) + "." + b64(ct);
}
export async function unseal(secret: string, sealed: string): Promise<string> {
  const [iv, ct] = sealed.split(".");
  return new TextDecoder().decode(await crypto.subtle.decrypt({ name: "AES-GCM", iv: unb64(iv) }, await storeKey(secret), unb64(ct)));
}
