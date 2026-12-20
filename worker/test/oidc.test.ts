import { test } from "node:test";
import assert from "node:assert/strict";
import { verifyOidc } from "../src/oidc.ts";

const b64 = (o: any) => Buffer.from(typeof o === "string" ? o : JSON.stringify(o)).toString("base64url");
const kp = await crypto.subtle.generateKey({ name: "RSASSA-PKCS1-v1_5", modulusLength: 2048, publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" }, true, ["sign", "verify"]);
const pub: any = await crypto.subtle.exportKey("jwk", kp.publicKey);
const jwks = { keys: [{ ...pub, kid: "k1" }] };
const now = 1_800_000_000;
const good = { iss: "https://token.actions.githubusercontent.com", aud: "runneragent", exp: now + 300, nbf: now - 10, repository: "azdevex/runneragent", ref: "refs/heads/main", event_name: "workflow_dispatch", job_workflow_ref: "azdevex/runneragent/.github/workflows/run-job.yml@refs/heads/main", run_id: "7" };
const expect = { now, audience: "runneragent", repository: "azdevex/runneragent", workflow: "run-job.yml" };
async function sign(claims: any, kid = "k1", key = kp.privateKey) {
  const head = b64({ alg: "RS256", kid }), body = b64(claims);
  const sig = Buffer.from(await crypto.subtle.sign("RSASSA-PKCS1-v1_5", key, new TextEncoder().encode(head + "." + body))).toString("base64url");
  return head + "." + body + "." + sig;
}
test("valid token passes", async () => assert.equal((await verifyOidc(await sign(good), jwks, expect)).run_id, "7"));
for (const [name, patch] of Object.entries({ audience: { aud: "x" }, issuer: { iss: "https://evil" }, repository: { repository: "other/repo" }, expired: { exp: now - 1000 }, ref: { ref: "refs/heads/x" }, event: { event_name: "push" }, workflow: { job_workflow_ref: "azdevex/runneragent/.github/workflows/other.yml@refs/heads/main" } }))
  test("rejects wrong " + name, async () => assert.rejects(verifyOidc(await sign({ ...good, ...patch }), jwks, expect)));
test("rejects bad signature", async () => {
  const other = await crypto.subtle.generateKey({ name: "RSASSA-PKCS1-v1_5", modulusLength: 2048, publicExponent: new Uint8Array([1, 0, 1]), hash: "SHA-256" }, true, ["sign", "verify"]);
  await assert.rejects(verifyOidc(await sign(good, "k1", other.privateKey), jwks, expect));
});
test("rejects unknown key id", async () => assert.rejects(verifyOidc(await sign(good, "nope"), jwks, expect)));
