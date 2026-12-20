// GitHub Actions OIDC verification: signature (RS256 against the issuer's JWKS) and claims.
export type Claims = Record<string, any>;
export interface OidcExpect { now: number; audience: string; repository: string; workflow: string }

export function b64urlToBytes(s: string): Uint8Array {
  s = s.replace(/-/g, "+").replace(/_/g, "/");
  s += "=".repeat((4 - (s.length % 4)) % 4);
  const bin = atob(s);
  const out = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i);
  return out;
}
const dec = (s: string) => JSON.parse(new TextDecoder().decode(b64urlToBytes(s)));

export async function verifyOidc(token: string, jwks: { keys: any[] }, e: OidcExpect): Promise<Claims> {
  const parts = token.split(".");
  if (parts.length !== 3) throw new Error("malformed token");
  const header = dec(parts[0]);
  if (header.alg !== "RS256") throw new Error("bad alg");
  const jwk = jwks.keys.find((k) => k.kid === header.kid && k.kty === "RSA");
  if (!jwk) throw new Error("unknown key");
  const key = await crypto.subtle.importKey("jwk", { kty: jwk.kty, n: jwk.n, e: jwk.e, alg: "RS256", ext: true }, { name: "RSASSA-PKCS1-v1_5", hash: "SHA-256" }, false, ["verify"]);
  const ok = await crypto.subtle.verify("RSASSA-PKCS1-v1_5", key, b64urlToBytes(parts[2]), new TextEncoder().encode(parts[0] + "." + parts[1]));
  if (!ok) throw new Error("bad signature");
  const c: Claims = dec(parts[1]);
  if (c.iss !== "https://token.actions.githubusercontent.com") throw new Error("bad issuer");
  const aud = Array.isArray(c.aud) ? c.aud : [c.aud];
  if (!aud.includes(e.audience)) throw new Error("bad audience");
  if (typeof c.exp !== "number" || c.exp + 60 < e.now) throw new Error("expired");
  if (typeof c.nbf === "number" && c.nbf - 60 > e.now) throw new Error("not yet valid");
  if (c.repository !== e.repository) throw new Error("wrong repository");
  if (c.ref !== "refs/heads/main") throw new Error("wrong ref");
  if (c.event_name !== "workflow_dispatch") throw new Error("wrong event");
  if (typeof c.job_workflow_ref !== "string" || !c.job_workflow_ref.startsWith(e.repository + "/.github/workflows/" + e.workflow + "@")) throw new Error("wrong workflow");
  if (!c.run_id) throw new Error("no run id");
  return c;
}
