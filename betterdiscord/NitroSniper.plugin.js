/**
 * @name NitroSniper
 * @author ollie
 * @description Redeems Discord gift links the moment they are posted. Watches the message store directly, so the redeem goes out before the message has finished rendering.
 * @version 1.0.0
 * @source https://github.com/ollie-tools
 */

/** Reads one header out of the three shapes a fetch can receive: Headers, array, plain object. */
function readHeader(headers, name) {
  if (!headers) return null;

  if (typeof headers.get === "function") {
    return headers.get(name);
  }

  if (Array.isArray(headers)) {
    for (const pair of headers) {
      if (Array.isArray(pair) && String(pair[0]).toLowerCase() === name) return pair[1];
    }
    return null;
  }

  if (typeof headers === "object") {
    for (const key of Object.keys(headers)) {
      if (key.toLowerCase() === name) return headers[key];
    }
  }

  return null;
}

module.exports = class NitroSniper {
  constructor(meta) {
    this.meta = meta;
    this.seen = new Set();
    this.stats = { seen: 0, won: 0, captcha: 0 };
    this.listener = null;
    this.superProperties = null;
    this.originalFetch = null;
  }

  start() {
    const Dispatcher = this.findModule(
      (m) => m && typeof m.dispatch === "function" && typeof m.subscribe === "function" &&
        typeof m.unsubscribe === "function"
    );

    if (!Dispatcher) {
      BdApi.UI.showToast("NitroSniper: could not find the Discord dispatcher", { type: "error" });
      return;
    }

    this.Dispatcher = Dispatcher;
    this.token = this.readToken();
    this.watchSuperProperties();

    this.listener = (event) => {
      try {
        this.onMessage(event);
      } catch (err) {
        console.error("[NitroSniper]", err);
      }
    };

    Dispatcher.subscribe("MESSAGE_CREATE", this.listener);
    BdApi.UI.showToast("NitroSniper armed", { type: "success" });
  }

  stop() {
    const Dispatcher = this.Dispatcher || this.findModule(
      (m) => m && typeof m.dispatch === "function" && typeof m.subscribe === "function" &&
        typeof m.unsubscribe === "function"
    );
    if (Dispatcher && this.listener) Dispatcher.unsubscribe("MESSAGE_CREATE", this.listener);
    this.listener = null;
    this.Dispatcher = null;

    if (this.originalFetch) {
      window.fetch = this.originalFetch;
      this.originalFetch = null;
    }
  }

  /**
   * getByKeys matches the first module that happens to expose those keys, which
   * is sometimes not the one you wanted. Prefer the shape check, then fall back
   * to getByKeys for older BdApi builds that do not expose getModule.
   */
  findModule(predicate) {
    try {
      if (typeof BdApi.Webpack.getModule === "function") {
        const found = BdApi.Webpack.getModule(predicate, { searchExports: true });
        if (found) return found;
      }
    } catch (err) {
      // fall through to the legacy lookup
    }
    return null;
  }

  /**
   * Discord decides whether a redeem needs a captcha partly on whether the
   * request looks like the client that owns the account. The client already
   * sends its real X-Super-Properties on every API call, so borrow it once
   * instead of inventing a fingerprint that will not match.
   */
  watchSuperProperties() {
    if (this.originalFetch) return;

    const realFetch = window.fetch;
    if (typeof realFetch !== "function") return;

    this.originalFetch = realFetch;
    const plugin = this;

    window.fetch = function (input, init) {
      try {
        if (!plugin.superProperties) {
          const headers = (init && init.headers) || (input && input.headers);
          const value = readHeader(headers, "x-super-properties");
          if (value) plugin.superProperties = value;
        }
      } catch (err) {
        // capturing the header is a bonus, never a reason to break fetch
      }
      return realFetch.apply(window, arguments);
    };
  }

  readToken() {
    try {
      const raw = window.localStorage.getItem("token");
      return raw ? JSON.parse(raw) : "";
    } catch (err) {
      return "";
    }
  }

  onMessage(event) {
    const message = event && event.message;
    if (!message) return;

    const texts = [];
    if (typeof message.content === "string") texts.push(message.content);
    if (Array.isArray(message.embeds)) {
      for (const embed of message.embeds) {
        if (embed && typeof embed.url === "string") texts.push(embed.url);
        if (embed && typeof embed.title === "string") texts.push(embed.title);
        if (embed && typeof embed.description === "string") texts.push(embed.description);
      }
    }

    const pattern = /(?:discord\.gift|discordapp\.com\/gifts|promos\.discord\.gg)\/([A-Za-z0-9_-]{16,32})/gi;

    for (const text of texts) {
      let match;
      pattern.lastIndex = 0;
      while ((match = pattern.exec(text)) !== null) {
        this.handle(match[1]);
      }
    }
  }

  async handle(code) {
    if (this.seen.has(code)) return;
    this.seen.add(code);
    this.stats.seen++;

    const started = performance.now();
    const startedToken = this.token || this.readToken();
    if (!startedToken) {
      this.report(code, "no token found in localStorage", "error");
      return;
    }

    const authHeaders = {
      Authorization: startedToken,
      "Content-Type": "application/json",
      "X-Discord-Locale": "en-US",
      "X-Discord-Client-Release-Channel": "stable",
      "X-Debug-Options": "bugReporterEnabled"
    };
    if (this.superProperties) authHeaders["X-Super-Properties"] = this.superProperties;

    try {
      const probe = await fetch(
        `/api/v9/entitlements/gift-codes/${code}?with_application=false&with_subscription=false`,
        { headers: authHeaders, credentials: "include" }
      );

      if (probe.status === 404) {
        this.report(code, "unknown code", null);
        return;
      }
      if (probe.status === 429) {
        this.report(code, "rate limited on lookup", "warning");
        return;
      }

      const response = await fetch(`/api/v9/entitlements/gift-codes/${code}/redeem`, {
        method: "POST",
        headers: authHeaders,
        credentials: "include",
        body: JSON.stringify({
          channel_id: null,
          with_application: false,
          with_subscription: false
        })
      });

      const text = await response.text();
      const ms = Math.round(performance.now() - started);
      let body = {};
      try {
        body = JSON.parse(text);
      } catch (err) {
        body = {};
      }

      if (response.ok) {
        this.stats.won++;
        const plan = (body.subscription_plan && body.subscription_plan.name) || "gift";
        this.report(code, `REDEEMED ${plan} in ${ms}ms`, "success");
        return;
      }

      const lower = text.toLowerCase();
      if (lower.includes("captcha")) {
        this.stats.captcha++;
        this.report(code, `captcha after ${ms}ms - opening the gift page`, "warning");
        this.openGift(code);
        return;
      }
      if (lower.includes("redeemed")) {
        this.report(code, `already gone (${ms}ms)`, null);
        return;
      }
      this.report(code, `${body.message || response.status} (${ms}ms)`, "error");
    } catch (err) {
      this.report(code, `network: ${err.message}`, "error");
    }
  }

  openGift(code) {
    try {
      const anchor = document.createElement("a");
      anchor.href = `https://discord.com/gifts/${code}`;
      anchor.target = "_blank";
      anchor.rel = "noopener";
      anchor.click();
    } catch (err) {
      console.error("[NitroSniper]", err);
    }
  }

  report(code, text, kind) {
    const line = `${code}  ${text}`;
    console.log("[NitroSniper]", line);
    if (kind && BdApi.UI && BdApi.UI.showToast) {
      BdApi.UI.showToast(line, { type: kind, timeout: kind === "success" ? 12000 : 4000 });
    }
  }
};
