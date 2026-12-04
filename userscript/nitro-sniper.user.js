// ==UserScript==
// @name         Nitro Sniper (web client)
// @namespace    ollie-tools
// @version      1.0.0
// @description  Redeems Discord gift links the instant they are posted, without waiting for the message to render. Works on the web client by reading the gateway socket directly.
// @author       ollie
// @match        https://discord.com/*
// @match        https://ptb.discord.com/*
// @match        https://canary.discord.com/*
// @run-at       document-start
// @grant        none
// ==/UserScript==

/*
 * Why a socket hook instead of watching the message list:
 *
 * The web client already holds an open gateway WebSocket. Every message Discord
 * sends arrives there first, long before React builds a DOM node for it. If you
 * hook the constructor before Discord creates its socket, you see each payload
 * at the wire and the redeem call goes out while every other client is still
 * deciding whether to render.
 *
 * Frames are zlib-compressed, so the hook feeds them through DecompressionStream
 * and keeps one stream per socket (Discord uses a single continuous zlib stream
 * per connection, not one per message).
 *
 * Redeeming with the page's own session is also what keeps the captcha away:
 * same token, same cookies, same IP, same X-Super-Properties as the client that
 * Discord already trusts.
 */

(function () {
  "use strict";

  if (!/(^|\.)discord\.com$/.test(location.hostname)) return;
  if (typeof window.DecompressionStream !== "function") return;

  var GIFT_RE = /(?:discord\.gift|discordapp\.com\/gifts|promos\.discord\.gg)\/([A-Za-z0-9_-]{16,32})/gi;
  var MAX_BUFFER = 4 * 1024 * 1024;

  var seen = Object.create(null);
  var superProperties = null;
  var stats = { seen: 0, won: 0, captcha: 0 };
  var working = 0;

  /* ---------- capture X-Super-Properties from Discord's own requests ---------- */

  var realFetch = window.fetch;
  if (typeof realFetch === "function") {
    window.fetch = function (input, init) {
      try {
        var headers = (init && init.headers) || (input && input.headers);
        if (headers) {
          var value = null;
          if (typeof headers.get === "function") {
            value = headers.get("X-Super-Properties");
          } else if (Array.isArray(headers)) {
            for (var i = 0; i < headers.length; i++) {
              if (String(headers[i][0]).toLowerCase() === "x-super-properties") value = headers[i][1];
            }
          } else if (typeof headers === "object") {
            for (var key in headers) {
              if (key.toLowerCase() === "x-super-properties") value = headers[key];
            }
          }
          if (value && !superProperties) {
            superProperties = value;
            markReady();
          }
        }
      } catch (err) {
        /* header capture is a bonus, never a reason to break fetch */
      }
      return realFetch.apply(this, arguments);
    };
  }

  /* ---------- auth ---------- */

  function token() {
    try {
      var raw = localStorage.getItem("token");
      if (!raw) return "";
      var parsed = JSON.parse(raw);
      return typeof parsed === "string" ? parsed : "";
    } catch (err) {
      return "";
    }
  }

  async function redeemy(code) {
    var auth = token();
    if (!auth) {
      toast("not logged in - no token in localStorage", true);
      return;
    }

    var headers = {
      Authorization: auth,
      "Content-Type": "application/json",
      "X-Discord-Locale": "en-US",
      "X-Discord-Client-Release-Channel": "stable",
      "X-Debug-Options": "bugReporterEnabled"
    };
    if (superProperties) headers["X-Super-Properties"] = superProperties;

    var started = performance.now();

    try {
      var check = await realFetch(
        "https://discord.com/api/v9/entitlements/gift-codes/" +
          code +
          "?with_application=false&with_subscription=false",
        { headers: headers, credentials: "include" }
      );

      if (check.status === 404) {
        log(code + "  unknown code", "dim");
        return;
      }
      if (check.status === 429) {
        log(code + "  rate limited on lookup", "warn");
        return;
      }

      var res = await realFetch(
        "https://discord.com/api/v9/entitlements/gift-codes/" + code + "/redeem",
        {
          method: "POST",
          headers: headers,
          credentials: "include",
          body: JSON.stringify({
            channel_id: null,
            with_application: false,
            with_subscription: false
          })
        }
      );

      var text = await res.text();
      var body = {};
      try {
        body = JSON.parse(text);
      } catch (err) {
        body = {};
      }

      var ms = Math.round(performance.now() - started);

      if (res.ok) {
        stats.won++;
        var plan = (body.subscription_plan && body.subscription_plan.name) || "gift";
        log("REDEEMED " + code + "  " + plan + "  " + ms + "ms", "good");
        toast("Nitro sniped: " + plan + " (" + ms + "ms)", false);
        return;
      }

      if (res.status === 429) {
        log(code + "  rate limited " + (body.retry_after || "?") + "s", "warn");
        return;
      }

      var raw = String(text).toLowerCase();
      if (raw.indexOf("captcha") !== -1) {
        stats.captcha++;
        log(code + "  captcha challenge after " + ms + "ms", "bad");
        toast("Captcha on that one - clicking through", true);
        openGift(code);
        return;
      }
      if (raw.indexOf("redeemed") !== -1) {
        log(code + "  already gone (" + ms + "ms)", "dim");
        return;
      }
      log(code + "  " + (body.message || res.status) + "  " + ms + "ms", "warn");
    } catch (err) {
      log(code + "  network: " + err.message, "bad");
    }
  }

  function openGift(code) {
    var a = document.createElement("a");
    a.href = "https://discord.com/gifts/" + code;
    a.target = "_blank";
    a.rel = "noopener";
    a.click();
  }

  /* ---------- gateway frame handling ---------- */

  function handle(payload) {
    if (!payload || payload.op !== 0 || payload.t !== "MESSAGE_CREATE") return;
    var message = payload.d;
    if (!message) return;

    var texts = [];
    if (typeof message.content === "string") texts.push(message.content);
    if (Array.isArray(message.embeds)) {
      for (var i = 0; i < message.embeds.length; i++) {
        var embed = message.embeds[i] || {};
        if (typeof embed.url === "string") texts.push(embed.url);
        if (typeof embed.title === "string") texts.push(embed.title);
        if (typeof embed.description === "string") texts.push(embed.description);
      }
    }

    for (var t = 0; t < texts.length; t++) {
      GIFT_RE.lastIndex = 0;
      var match;
      while ((match = GIFT_RE.exec(texts[t])) !== null) {
        var code = match[1];
        if (seen[code]) continue;
        seen[code] = true;
        stats.seen++;
        working++;
        update();
        log("found " + code, "code");

        redeemy(code).finally(function () {
          working = Math.max(0, working - 1);
          update();
        });
      }
    }
  }

  function splitJson(text, carry) {
    var buffer = carry + text;
    var out = [];
    var depth = 0;
    var inString = false;
    var escaped = false;
    var start = -1;

    for (var i = 0; i < buffer.length; i++) {
      var ch = buffer[i];
      if (inString) {
        if (escaped) escaped = false;
        else if (ch === "\\") escaped = true;
        else if (ch === '"') inString = false;
        continue;
      }
      if (ch === '"') {
        inString = true;
        continue;
      }
      if (ch === "{") {
        if (depth === 0) start = i;
        depth++;
      } else if (ch === "}") {
        depth--;
        if (depth === 0 && start >= 0) {
          out.push(buffer.slice(start, i + 1));
          start = -1;
        }
      }
    }

    if (depth !== 0 && start >= 0) {
      return { payloads: out, carry: buffer.slice(start) };
    }
    return { payloads: out, carry: "" };
  }

  /*
   * A Discord socket delivers frames in one of two shapes depending on whether
   * the client asked for `compress=zlib-stream` or left compression to the
   * browser's permessage-deflate negotiation:
   *
   *   zlib-stream   -> binary frames, each a slice of one continuous zlib
   *                    stream, first byte always 0x78
   *   permessage    -> the browser already inflated it, so the payload is
   *                    plain JSON, first byte 0x7B ('{')
   *
   * The mode is decided once, from the first frame, and never re-guessed. A
   * later frame can legitimately begin with 0x7B by coincidence, so guessing
   * per frame would eventually corrupt the stream.
   */
  function attach(ws) {
    var streamDecoder = new TextDecoder("utf-8");
    var mode = null;
    var stream = null;
    var writer = null;
    var carry = "";
    var closed = false;

    function dispatch(text) {
      var split = splitJson(text, carry);
      carry = split.carry;

      if (carry.length > MAX_BUFFER) carry = "";

      for (var i = 0; i < split.payloads.length; i++) {
        try {
          handle(JSON.parse(split.payloads[i]));
        } catch (err) {
          /* a frame we cannot read is a frame we skip */
        }
      }
    }

    function startStream() {
      if (stream) return;
      stream = new DecompressionStream("deflate");
      writer = stream.writable.getWriter();
      var reader = stream.readable.getReader();

      reader.read().then(function read(result) {
        if (result.done || closed) return;
        dispatch(streamDecoder.decode(result.value, { stream: true }));
        return reader.read().then(read);
      }).catch(function () {
        /* the stream died; nothing more can be read off this socket */
        closed = true;
      });
    }

    function feed(view) {
      if (closed || view.length === 0) return;

      if (mode === null) {
        mode = view[0] === 0x7b ? "text" : "zlib";
      }

      if (mode === "text") {
        dispatch(new TextDecoder("utf-8").decode(view));
        return;
      }

      startStream();
      if (!writer) return;
      writer.write(view).catch(function () {
        closed = true;
      });
    }

    ws.addEventListener("message", function (event) {
      if (closed) return;
      var data = event.data;

      if (typeof data === "string") {
        mode = "text";
        dispatch(data);
      } else if (data instanceof ArrayBuffer) {
        feed(new Uint8Array(data));
      } else if (data && typeof data.arrayBuffer === "function") {
        data.arrayBuffer().then(function (buffer) {
          feed(new Uint8Array(buffer));
        }, function () {});
      }
    });

    ws.addEventListener("close", function () {
      closed = true;
      try {
        if (writer) writer.close();
      } catch (err) {
        /* already closed */
      }
    });
  }

  var RealWebSocket = window.WebSocket;
  if (RealWebSocket && !RealWebSocket.__sniperHooked) {
    var Hooked = function (url, protocols) {
      var ws = protocols === undefined ? new RealWebSocket(url) : new RealWebSocket(url, protocols);
      try {
        var host = "";
        try {
          host = new URL(String(url), location.href).hostname;
        } catch (err) {
          host = "";
        }

        // gateway.discord.gg, gateway-us-east1-b.discord.gg, ...
        if (host === "discord.gg" || /\.discord\.gg$/.test(host)) {
          ws.binaryType = "arraybuffer";
          attach(ws);
        }
      } catch (err) {
        /* the socket still works even if the hook does not */
      }
      return ws;
    };
    Hooked.prototype = RealWebSocket.prototype;
    Object.setPrototypeOf(Hooked, RealWebSocket);
    // CONNECTING / OPEN / CLOSING / CLOSED are inherited through the prototype
    // chain above. Assigning them here would throw: in strict mode you cannot
    // write to an inherited, non-writable property, and that failure would
    // abort the install before window.WebSocket is ever replaced.
    Hooked.__sniperHooked = true;
    window.WebSocket = Hooked;
  }

  /* ---------- ui ---------- */

  var panel = null;

  function buildPanel() {
    if (panel || !document.body) return;
    panel = document.createElement("div");
    panel.id = "ns-panel";
    panel.style.cssText = [
      "position:fixed", "right:14px", "bottom:14px", "z-index:2147483000",
      "width:196px", "background:#111214", "color:#dbdee1",
      "border:1px solid #2b2d31", "border-radius:10px", "padding:10px",
      "font:12px/1.4 'gg sans',Whitney,Helvetica,Arial,sans-serif",
      "box-shadow:0 8px 24px rgba(0,0,0,.55)"
    ].join(";");

    var head = document.createElement("div");
    head.style.cssText = "display:flex;justify-content:space-between;align-items:center;font-weight:600;margin-bottom:6px";
    head.innerHTML =
      '<span>Nitro sniper</span><span id="ns-state" style="font-weight:400;color:#949ba4">booting</span>';

    var counts = document.createElement("div");
    counts.id = "ns-counts";
    counts.style.cssText = "color:#949ba4;margin-bottom:6px";
    counts.textContent = "0 seen · 0 won";

    var feed = document.createElement("div");
    feed.id = "ns-feed";
    feed.style.cssText =
      "height:96px;overflow-y:auto;font-family:Consolas,monospace;font-size:11px;color:#b5bac1;border-top:1px solid #2b2d31;padding-top:6px";

    panel.appendChild(head);
    panel.appendChild(counts);
    panel.appendChild(feed);
    document.body.appendChild(panel);
  }

  function update() {
    var counts = document.getElementById("ns-counts");
    if (counts) {
      counts.textContent =
        stats.seen + " seen · " + stats.won + " won" + (stats.captcha ? " · " + stats.captcha + " captcha" : "");
    }
    var state = document.getElementById("ns-state");
    if (state) state.textContent = working ? "working" : superProperties ? "armed" : "waiting";
  }

  function log(text, kind) {
    var feed = document.getElementById("ns-feed");
    if (!feed) return;
    var row = document.createElement("div");
    row.textContent = new Date().toLocaleTimeString() + "  " + text;
    row.style.color =
      kind === "good" ? "#3ba55d" : kind === "bad" ? "#ed4245" : kind === "warn" ? "#faa61a" : kind === "code" ? "#00a8fc" : "#80848e";
    feed.appendChild(row);
    feed.scrollTop = feed.scrollHeight;
    while (feed.childElementCount > 80) feed.removeChild(feed.firstChild);
  }

  function toast(text, bad) {
    log(text, bad ? "bad" : "good");
  }

  function markReady() {
    update();
  }

  function boot() {
    buildPanel();
    update();
    log("hook installed", "code");
    if (!token()) log("no token in localStorage yet", "warn");
  }

  if (document.body) boot();
  else document.addEventListener("DOMContentLoaded", boot, { once: true });

  update();
})();
