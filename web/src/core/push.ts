import type { Api, PushSubscriptionBody } from "./api";
import { decode } from "./b64url";

export interface PushControl {
  // With prompt false it only subscribes when permission was already granted.
  enable(token: string, prompt?: boolean): Promise<boolean>;
  // Without a token only the local subscription is dropped (the relay already forgot the device).
  disable(token?: string): Promise<void>;
}

export function pushSupported(): boolean {
  return typeof navigator !== "undefined" && "serviceWorker" in navigator && typeof PushManager !== "undefined" && typeof Notification !== "undefined";
}

export async function registerServiceWorker(): Promise<ServiceWorkerRegistration | null> {
  if (typeof navigator === "undefined" || !("serviceWorker" in navigator)) return null;
  try {
    return await navigator.serviceWorker.register("/sw.js");
  } catch {
    return null;
  }
}

// Some browsers don't expose the key, in which case the subscription is assumed to be fine.
function usesKey(subscription: PushSubscription, key: Uint8Array): boolean {
  const current = subscription.options?.applicationServerKey;
  if (!current) return true;
  const bytes = new Uint8Array(current);
  return bytes.length === key.length && bytes.every((byte, i) => byte === key[i]);
}

export function createPushControl(api: Api): PushControl {
  return {
    async enable(token, prompt = true) {
      if (!pushSupported()) return false;
      const permission = prompt ? await Notification.requestPermission() : Notification.permission;
      if (permission !== "granted") return false;
      await registerServiceWorker();
      const registration = await navigator.serviceWorker.ready;
      const { publicKey } = await api.getVapid();
      const applicationServerKey = decode(publicKey);
      let subscription = await registration.pushManager.getSubscription();
      // A relay whose VAPID keys changed can't push to a subscription made with the old ones.
      if (subscription && !usesKey(subscription, applicationServerKey)) {
        await subscription.unsubscribe();
        subscription = null;
      }
      subscription ??= await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey });
      const json = subscription.toJSON();
      if (!json.endpoint || !json.keys?.p256dh || !json.keys?.auth) return false;
      const body: PushSubscriptionBody = { endpoint: json.endpoint, keys: { p256dh: json.keys.p256dh, auth: json.keys.auth } };
      await api.putPush(token, body);
      return true;
    },
    async disable(token) {
      if (token) await api.deletePush(token);
      if (!pushSupported()) return;
      const registration = await navigator.serviceWorker.getRegistration();
      await (await registration?.pushManager.getSubscription())?.unsubscribe();
    },
  };
}
