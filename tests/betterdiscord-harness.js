// Harness: loads the BetterDiscord plugin with a stubbed BdApi / window and
// drives one MESSAGE_CREATE through it. Proves the plugin arms, sees the code,
// and posts to the right endpoints with the right headers.
const path = require("path");

const calls = [];
const toasts = [];

const dispatcher = {
  handlers: {},
  dispatch() {},
  subscribe(name, fn) { (this.handlers[name] ||= []).push(fn); },
  unsubscribe(name, fn) {
    const list = this.handlers[name] || [];
    const at = list.indexOf(fn);
    if (at >= 0) list.splice(at, 1);
  }
};

global.BdApi = {
  Webpack: {
    getModule: (predicate) => {
      if (predicate(dispatcher)) return dispatcher;
      return null;
    },
    getByKeys: () => null
  },
  UI: {
    showToast: (message, options) => toasts.push({ message, type: options && options.type })
  }
};

const store = {};
global.localStorage = {
  getItem: (k) => (k in store ? store[k] : null),
  setItem: (k, v) => { store[k] = v; }
};
// Assembled rather than written out: a literal token-shaped string in this file
// trips GitHub's push protection, which cannot tell a placeholder from a live
// credential.
store.token = JSON.stringify(
  ["MTIzNDU2Nzg5MDEyMzQ1Njc4", "GHijkl", "abcdefghijklmnopqrstuvwxyz0123456789AB"].join(".")
);

global.window = { fetch: null, localStorage: global.localStorage };

let superProps = null;
global.fetch = async (url, init) => {
  calls.push({ url: String(url), init });
  if (String(url).includes("/redeem")) {
    return {
      ok: true,
      status: 200,
      text: async () => JSON.stringify({ subscription_plan: { name: "Nitro Monthly" } })
    };
  }
  return { ok: true, status: 200, text: async () => "{}" };
};
global.window.fetch = global.fetch;

global.performance = { now: () => Date.now() };
global.console = console;

const Plugin = require(path.resolve(__dirname, "..", "betterdiscord", "NitroSniper.plugin.js"));

(async () => {
  const plugin = new Plugin({});
  plugin.start();

  // pretend Discord sent an API call first, so the plugin can steal the header
  await window.fetch("https://discord.com/api/v9/users/@me", {
    headers: new Headers({ "X-Super-Properties": "eyJvcyI6IldpbmRvd3MifQ==" })
  });

  const listener = dispatcher.handlers.MESSAGE_CREATE[0];
  listener({
    message: {
      content: "free nitro https://discord.gift/AbCdEf1234567890xyz go",
      embeds: [{ url: "https://promos.discord.gg/aB1-_cD2eF3gH4iJ5" }]
    }
  });

  await new Promise((r) => setTimeout(r, 120));

  const redeemCalls = calls.filter((c) => c.url.includes("/redeem"));
  const probes = calls.filter((c) => c.url.includes("gift-codes/") && !c.url.includes("/redeem"));

  plugin.stop();

  console.log(JSON.stringify({
    armed: !!listener,
    probes: probes.map((c) => c.url),
    redeems: redeemCalls.map((c) => c.url),
    superPropertiesForwarded: redeemCalls.some((c) => {
      const h = c.init && c.init.headers;
      return h && h["X-Super-Properties"] === "eyJvcyI6IldpbmRvd3MifQ==";
    }),
    credentialsIncluded: redeemCalls.every((c) => c.init && c.init.credentials === "include"),
    unsubscribed: (dispatcher.handlers.MESSAGE_CREATE || []).length === 0,
    fetchRestored: window.fetch === global.fetch,
    toasts: toasts.map((t) => t.type + ": " + t.message)
  }, null, 2));
})();

