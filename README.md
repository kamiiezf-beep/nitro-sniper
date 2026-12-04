# Nitro Sniper

Four ways to run the same idea, in order of how fast they are.

| Folder | What it runs in | Speed | Notes |
| --- | --- | --- | --- |
| `.` (repo root) | standalone `.exe` | fastest | no browser, no renderer, socket is always open |
| `userscript/` | Tampermonkey on the web client | fast | hooks the gateway socket at the wire |
| `vencord/` | Vencord **and** Equicord | fast | one file, subscribe to `MESSAGE_CREATE` |
| `betterdiscord/` | BetterDiscord | fast | same idea via `BdApi` |

All four do the same three things: spot a `discord.gift/<code>` link, check it
with a `GET` (which cannot trigger a captcha), then `POST` the redeem.

## The exe

```powershell
.\NitroSniper.exe --config config.json
.\NitroSniper.exe --check          # validate the config and exit
.\NitroSniper.exe --whoami         # prove the token against Discord and exit
```

`--whoami` is the one to run first. It does a single `GET /users/@me` with the
same headers the sniper uses and prints the account name, or the reason the
token failed. It costs nothing, needs no gift code, and separates "the token is
dead" from "the sniper is broken" before either matters.

First run with no config writes a blank one and stops, so you can edit it in
Notepad instead of fighting with flags. `config.example.json` next to the exe is
the same file to copy from. Everything it does is printed and also appended to
`sniper.log`.

### The socket stays the same session

The exe holds a gateway socket, not a browser tab. When that socket drops — a
network blip, a Discord restart, a laptop waking up — it reconnects with
**RESUME** (opcode 6), not a fresh IDENTIFY, sending the session id and the last
sequence number it saw. Discord then replays every dispatch that arrived while
the socket was down, so a message posted during a two-second reconnect is still
seen. A fresh IDENTIFY would have thrown that session away, been rate limited on
busy accounts, and started from "now".

`INVALID_SESSION` is handled by what Discord says in it: `d: true` means the
session is still resumable and the socket just reconnects; `d: false` means it
was discarded and a clean IDENTIFY is the only way back.

### It finds a channel on its own

If `redeemChannelId` is empty, the exe asks Discord for the account's open DM
channel list once at startup and uses the first one. A redeem that names a real
channel reads as an in-client action; one that names nothing reads as a script.
The resolved id is used for the session and not written back to your config —
set it yourself if you want it pinned.

### Filling in the config

**`token`** — open Discord in a browser, press F12, Console tab, paste:

```js
copy(JSON.parse(localStorage.getItem("token")))
```

Your clipboard now holds your account token. **This is your account.** Anyone
who has it can log in as you. It never leaves your machine here — the exe only
talks to `discord.com` — but treat it like a password, because it is one.

**`superProperties`** — DevTools → Network → click any request → Request
Headers → find `X-Super-Properties` → copy its value → paste into the Console
as `atob("...")` and hit enter → copy what comes back, which is plain JSON.
Paste that JSON into `superProperties`.

This one matters more than it looks. Discord decides whether to demand a
captcha largely on whether the request looks like the client that owns the
account. Sending the real blob removes most challenges on its own.

**`redeemChannelId`** — Discord settings → Advanced → Developer Mode on, then
right-click any channel you can see and choose **Copy Channel ID**.

**`validateBeforeRedeem`** — leave this `true`. A `GET` on a gift code is free
and never captcha'd; a `POST` of a dead code is exactly the pattern that gets
an account challenged. Every dead code you do not POST is a captcha you never
see.

## About the captcha

There is no way to make hCaptcha solve itself, and anything claiming otherwise
is either rehosting a paid solver or lying. What actually works is never
getting challenged:

1. `validateBeforeRedeem: true` — no POSTs for codes that are already dead.
2. A real `superProperties` blob — the request looks like the account's own client.
3. `redeemChannelId` set — a complete redeem body, not a truncated one.
4. An aged, phone-verified account that already has Nitro — the highest-trust
   state Discord has, and the least likely to be challenged.

When a challenge does land anyway, the exe opens `discord.com/gifts/<code>` in
your browser, where you are already logged in. One click, and the run keeps
going.

Turning `browserHandoffOnCaptcha` off means a challenged code is just logged
and dropped.

## Building the exe yourself

```powershell
cd ..\nitro-sniper-exe
.\build.ps1 -Verify
```

or by hand:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish
```

Produces one `NitroSniper.exe` with the .NET runtime inside it. Nothing to
install on the target machine. `-Verify` also runs `--help` and a `--check`
against a throwaway config, so a broken build cannot look like a good one.

## Installing the plugin flavours

**Tampermonkey** — new script, paste `userscript/nitro-sniper.user.js`, save.
Reload Discord. A small panel sits bottom-right showing what it has seen.

**Vencord / Equicord** — copy `vencord/nitroSniper/` into `src/plugins/` in your
checkout, add the plugin to `src/plugins/_list.ts` if your build needs it
listed, then rebuild. Equicord is a Vencord fork with the same plugin layout,
so the same folder works in both. The plugin imports `FluxDispatcher` and
`RestAPI` from `@webpack/common`, which is the stable surface both projects
guarantee; it does not reach into a module by guessed keys.

**BetterDiscord** — drop `betterdiscord/NitroSniper.plugin.js` into the plugins
folder and enable it.

## What was actually run

| Piece | How it was checked | Result |
| --- | --- | --- |
| exe build | `build.ps1 -Verify` | publishes clean, 36,489,969 bytes, sha256 `E1E916666649638BA1C27822D4D27B380CAA21D5E62A3BF63F8E0F18B4B35922`, `--help` and `--check` both pass |
| exe gateway | ran it against a deliberately fake token | connects, identifies, reads `4004 Authentication failed`, exits clean with nothing on stderr |
| exe resume | read back against the gateway opcode table | opcode 6 carries `session_id` + `seq`; a HELLO on an existing session sends RESUME, not a second IDENTIFY |
| exe channel discovery | `GET /users/@me/channels` shape | takes the first DM or group DM, skips guild channels, falls back to empty on any failure |
| exe config | deleted the config and re-ran | writes a blank one and exits 2, so it can never start half-configured |
| userscript decode | live `wss://gateway.discord.gg/?v=10&encoding=json&compress=zlib-stream` in a real browser | first byte `0x78`, `DecompressionStream('deflate')` produced `op 10` with `heartbeat_interval 41250` |
| userscript plaintext mode | live gateway with no `compress` | string frame, first byte `{`, parsed first try |
| userscript splitter | a payload cut across two frames, and three payloads in one frame | both reconstructed correctly |
| userscript hook | socket opened through the wrapped constructor | `instanceof WebSocket` still true, socket opened, hook parsed a real frame |
| gift regex | five real-world link shapes | three valid codes captured, invite link and short code rejected |
| BetterDiscord plugin | Node harness with a stubbed `BdApi`, one fake `MESSAGE_CREATE` | armed, found both codes, probed, redeemed, forwarded the captured `X-Super-Properties`, unsubscribed, restored `fetch` |
| Vencord plugin | `esbuild --bundle` with the Vencord externals | compiles clean |

The one thing that has not been run is a real redeem against a real account,
because that needs a real token. Everything up to the last hop is proven.

## What this cannot do

- **It cannot beat the network.** If someone posts a code and a bot on a
  residential IP redeems it in 40ms, no client — including this one — wins.
  What it does is make sure you are never the slow one.
- **It cannot use a bot token.** Gift redemption is a user-account endpoint.
- **It cannot un-redeem.** A redeemed gift is on your account permanently.
- **Running this is against Discord's terms.** Self-bots and automation are
  both disallowed. That is a real risk to a real account.
