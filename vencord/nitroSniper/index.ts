/*
 * Nitro Sniper - Vencord / Equicord plugin.
 *
 * Drop this folder into `src/plugins/nitroSniper/` in a Vencord (or Equicord)
 * checkout, then rebuild. Equicord is a Vencord fork with the same plugin
 * layout, so the same folder works in both.
 *
 * It subscribes to MESSAGE_CREATE on the flux dispatcher, which fires when the
 * gateway payload lands - before the message list has rendered - and posts the
 * redeem with the same session the client is already using, so the request
 * carries the account's real X-Super-Properties and cookies.
 */

import { FluxDispatcher, RestAPI, showToast } from "@webpack/common";
import definePlugin from "@utils/types";

const GIFT_PATTERN = /(?:discord\.gift|discordapp\.com\/gifts|promos\.discord\.gg)\/([A-Za-z0-9_-]{16,32})/gi;

const seen = new Set<string>();
const stats = { seen: 0, won: 0, captcha: 0 };
let listener: ((event: any) => void) | null = null;

function say(message: string, failure = false) {
    console.log(`[NitroSniper] ${message}`);
    try {
        // Discord's toast takes { text, variant }, not { message, type }. The
        // old call was a different API's shape entirely, threw, and was eaten
        // by this catch - so the plugin never actually toasted anything.
        showToast({
            text: message,
            variant: failure ? "critical" : "success",
        });
    } catch {
        // notifications are a courtesy; the log line already happened
    }
}

function textOf(message: any): string[] {
    const out: string[] = [];
    if (typeof message?.content === "string") out.push(message.content);

    if (Array.isArray(message?.embeds)) {
        for (const embed of message.embeds) {
            if (!embed) continue;
            for (const field of ["url", "title", "description"] as const) {
                if (typeof embed[field] === "string") out.push(embed[field]);
            }
        }
    }
    return out;
}

/* Discord's HTTP module returns { ok, status, body }, but a couple of the
 * wrappers hand back the body directly. Normalise both. */
function unwrap(result: any): any {
    if (result && typeof result === "object" && "body" in result && "status" in result) {
        return result.body;
    }
    return result;
}

async function redeem(code: string) {
    const started = performance.now();

    try {
        const probe = unwrap(
            await RestAPI.get({
                url: `/entitlements/gift-codes/${code}?with_application=false&with_subscription=false`,
            })
        );

        // 10038 = Unknown Gift Code
        if (probe?.code === 10038) {
            console.log("[NitroSniper] unknown code", code);
            return;
        }

        const result = await RestAPI.post({
            url: `/entitlements/gift-codes/${code}/redeem`,
            body: {
                channel_id: null,
                with_application: false,
                with_subscription: false,
            },
        });

        const ms = Math.round(performance.now() - started);
        const body = unwrap(result);
        const plan = body?.subscription_plan?.name ?? body?.plan?.name ?? null;

        if (plan) {
            stats.won++;
            say(`Nitro sniped: ${plan} (${ms}ms)`);
            console.log("[NitroSniper] REDEEMED", code, plan, `${ms}ms`);
            return;
        }

        const text = JSON.stringify(body ?? "").toLowerCase();

        if (text.includes("captcha")) {
            stats.captcha++;
            say(`Captcha on ${code} - opening the gift page`, true);
            window.open(`https://discord.com/gifts/${code}`, "_blank", "noopener");
            return;
        }
        if (text.includes("redeemed") || body?.code === 10038) {
            console.log("[NitroSniper] already gone", code, `${ms}ms`);
            return;
        }
        console.log("[NitroSniper]", code, body?.message ?? "failed", `${ms}ms`);
    } catch (err: any) {
        // Vencord's RestAPI throws on a non-2xx, so the error body lands here
        const text = String(err?.body ?? err?.message ?? err).toLowerCase();
        if (text.includes("captcha")) {
            stats.captcha++;
            say(`Captcha on ${code} - opening the gift page`, true);
            window.open(`https://discord.com/gifts/${code}`, "_blank", "noopener");
            return;
        }
        console.log("[NitroSniper]", code, "failed", err?.body?.message ?? err?.message ?? err);
    }
}

export default definePlugin({
    name: "NitroSniper",
    description: "Redeems Discord gift links the instant they land, before the message renders",
    authors: [{ name: "ollie", id: 0n }],

    start() {
        listener = (event: any) => {
            const message = event?.message;
            if (!message) return;

            for (const text of textOf(message)) {
                GIFT_PATTERN.lastIndex = 0;
                let match: RegExpExecArray | null;
                while ((match = GIFT_PATTERN.exec(text)) !== null) {
                    const code = match[1];
                    if (seen.has(code)) continue;
                    seen.add(code);
                    stats.seen++;
                    console.log("[NitroSniper] found", code);
                    void redeem(code);
                }
            }
        };

        FluxDispatcher.subscribe("MESSAGE_CREATE", listener);
        console.log("[NitroSniper] armed");
    },

    stop() {
        if (listener) {
            FluxDispatcher.unsubscribe("MESSAGE_CREATE", listener);
            listener = null;
        }
        seen.clear();
    },
});
