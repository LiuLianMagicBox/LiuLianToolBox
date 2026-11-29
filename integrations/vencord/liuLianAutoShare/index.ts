import * as DataStore from "@api/DataStore";
import definePlugin, { type PluginNative } from "@utils/types";
import { showToast, UserStore } from "@webpack/common";

import { getConnectedVoiceState, sharePatches, startShare } from "./driver";
import { sameRequest } from "./lease";
import type * as NativeApi from "./native";

const lastAttemptKey = "LiuLianAutoShare.lastAttempt";
let generation = 0;
let timer: number;
let lastSeen: string | undefined;
let reportedError = false;

async function poll(run: number, native: PluginNative<typeof NativeApi>) {
    try {
        const lease = await native.currentLease();
        // Selecting a channel precedes RTC connection. Do not spend the episode's only
        // attempt until Discord's local connection and voice state are both ready.
        if (run !== generation || !lease || lease.session === lastSeen || !getConnectedVoiceState(lease)) return;

        // Atomically reserve this episode before touching Discord. A reload or a manual stop
        // must not start the stream again while the same pair stays in the same channel.
        let claimed = false;
        await DataStore.update<string>(lastAttemptKey, previous => {
            claimed = previous !== lease.session;
            return lease.session;
        });
        if (run !== generation) return;
        lastSeen = lease.session;
        if (claimed) {
            reportedError = false;
            await startShare(lease, async () => {
                const current = await native.currentLease();
                return run === generation && UserStore.getCurrentUser()?.id === lease.userId && sameRequest(lease, current);
            });
        }
    } catch (error) {
        if (run === generation && !reportedError) {
            reportedError = true;
            console.warn("[LiuLianAutoShare] Automatic sharing unavailable:", error);
            const lang = document.documentElement.lang || navigator.language;
            const text = /^(zh-CN|zh-SG|zh-Hans)/i.test(lang) ? "无法自动共享。请在 Discord 中手动选择来源并点击 Go Live。"
                : /^en\b/i.test(lang) ? "Automatic sharing unavailable. Select the source in Discord and press Go Live."
                : "無法自動分享。請在 Discord 手動選取來源並按 Go Live。";
            showToast({ text, variant: "critical" });
        }
    } finally {
        if (run === generation) timer = window.setTimeout(() => void poll(run, native), 1500);
    }
}

export default definePlugin({
    name: "LiuLianAutoShare",
    description: "Start Go Live from a local LiuLianToolBox sharing request on Windows.",
    tags: ["Voice", "Media"],
    authors: [{ name: "LiuLianToolBox", id: 0n }],
    patches: sharePatches,
    start() {
        if (!IS_DISCORD_DESKTOP) return;
        const native = VencordNative.pluginHelpers.LiuLianAutoShare as PluginNative<typeof NativeApi> | undefined;
        if (typeof native?.currentLease !== "function")
            throw new Error("LiuLianAutoShare native helper is missing. Rebuild and install the matching Discord Desktop Vencord build.");
        reportedError = false;
        void poll(++generation, native);
    },
    stop() {
        ++generation;
        clearTimeout(timer);
    }
});
