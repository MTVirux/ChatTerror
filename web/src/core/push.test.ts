import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Api, PushSubscriptionBody } from "./api";
import { encode } from "./b64url";
import { createPushControl } from "./push";

const oldKey = new Uint8Array(65).fill(1);
const newKey = new Uint8Array(65).fill(2);

interface FakeSubscription {
  options?: { applicationServerKey: ArrayBuffer | null };
  unsubscribe: () => Promise<boolean>;
  toJSON: () => { endpoint: string; keys: { p256dh: string; auth: string } };
}

let current: FakeSubscription | null;
let created: number;
let saved: string[];

function subscription(endpoint: string, key: Uint8Array | null): FakeSubscription {
  return {
    options: { applicationServerKey: key && new Uint8Array(key).buffer },
    unsubscribe: async () => ((current = null), true),
    toJSON: () => ({ endpoint, keys: { p256dh: "p", auth: "a" } }),
  };
}

function control(relayKey: Uint8Array) {
  return createPushControl({
    getVapid: async () => ({ publicKey: encode(relayKey) }),
    putPush: async (_token: string, body: PushSubscriptionBody) => void saved.push(body.endpoint),
  } as unknown as Api);
}

beforeEach(() => {
  current = null;
  created = 0;
  saved = [];
  const pushManager = {
    getSubscription: async () => current,
    subscribe: async (options: { applicationServerKey: Uint8Array }) => {
      // Browsers refuse a second subscription with another key.
      if (current) throw new DOMException("already subscribed", "InvalidStateError");
      return (current = subscription(`new-${++created}`, options.applicationServerKey));
    },
  };
  const registration = { pushManager };
  vi.stubGlobal("navigator", { serviceWorker: { register: async () => registration, ready: Promise.resolve(registration) } });
  vi.stubGlobal("PushManager", class {});
  vi.stubGlobal("Notification", { permission: "granted", requestPermission: async () => "granted" });
});

afterEach(() => vi.unstubAllGlobals());

describe("enable", () => {
  it("subscribes a phone that has no subscription", async () => {
    expect(await control(newKey).enable("t")).toBe(true);
    expect(saved).toEqual(["new-1"]);
  });

  it("keeps a subscription made with the relay's current key", async () => {
    current = subscription("kept", newKey);
    expect(await control(newKey).enable("t")).toBe(true);
    expect(saved).toEqual(["kept"]);
    expect(created).toBe(0);
  });

  it("replaces a subscription made with a key the relay no longer uses", async () => {
    current = subscription("stale", oldKey);
    expect(await control(newKey).enable("t")).toBe(true);
    expect(saved).toEqual(["new-1"]);
  });

  it("keeps the subscription when the browser doesn't expose its key", async () => {
    current = subscription("unknown", null);
    expect(await control(newKey).enable("t")).toBe(true);
    expect(saved).toEqual(["unknown"]);
  });
});
