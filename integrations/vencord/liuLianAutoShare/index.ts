import * as DataStore from "@api/DataStore";
import definePlugin, { type PluginNative } from "@utils/types";
import { SelectedChannelStore, showToast, UserStore } from "@webpack/common";

import { sharePatches, startShare } from "./driver";
import { sameRequest } from "./lease";
import type * as NativeApi from "./native";

const Native = VencordNative.pluginHelpers.LiuLianAutoShare as PluginNative<typeof NativeApi>;
const lastAttemptKey = "LiuLianAutoShare.lastAttempt";
let generation = 0;
let timer: number;
let lastSeen: string | undefined;
let reportedError = false;

async function poll(run: number) {
    try {
        const lease = await Native.currentLease();
        if (run !== generation || !lease || lease.session === lastSeen || UserStore.getCurrentUser()?.id !== lease.userId
            || SelectedChannelStore.getVoiceChannelId() !== lease.channelId) return;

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
                const current = await Native.currentLease();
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
        if (run === generation) timer = window.setTimeout(() => void poll(run), 1500);
    }
}

export default definePlugin({
    name: "LiuLianAutoShare",
    description: "Start Go Live from a local LiuLianToolBox sharing request on Windows.",
    tags: ["Voice", "Media"],
    authors: [],
    patches: sharePatches,
    start() {
        reportedError = false;
        if (IS_DISCORD_DESKTOP && Native) void poll(++generation);
    },
    stop() {
        ++generation;
        clearTimeout(timer);
    }
});
