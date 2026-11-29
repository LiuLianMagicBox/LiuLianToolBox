import type { Patch } from "@utils/types";
import { extractAndLoadChunks, filters, findAll } from "@webpack";
import {
    ApplicationStreamingStore, ChannelStore, FluxDispatcher, MediaEngineStore, PermissionStore,
    PermissionsBits, RTCConnectionStore, SelectedChannelStore, UserStore, VoiceStateStore
} from "@webpack/common";

import { type Lease, matchesRtcConnection } from "./lease";

const guardName = "liuLianGuardNativeGoLive";
const declined = "LiuLianAutoShare declined launch";
const sourcesExport = "liuLianGoLiveSources";

// Discord Stable 681709: the picker enumerates sources and delegates to startStreamWithSource.
// https://discord.com/assets/e360fce2a02227ce.js
// https://discord.com/assets/web.4d3b6015e03beace.js
export const sharePatches: Omit<Patch, "plugin">[] = [
    {
        find: '"startStreamWithSource"',
        replacement: {
            // This return follows Discord's asynchronous permission check and resolves the actual
            // request, including any conversions from window source to process. Keep the ordinary
            // return byte-for-byte when the plugin-specific guard was not passed.
            match: /return(\(0,\i\.\i\)\(\{preset:\i,resolution:\i,frameRate:\i,soundshareEnabled:\i,streamDrawingEnabled:[^{}]+\}\)),(\(0,\i\.\i\))\((\i),(\i),(\{\.\.\.function\(\i\)\{.{1,2200}?\}\(\i\),audioSourceId:.{1,420}?\})\),\[!0,void 0\]/,
            replace: `if(typeof arguments[2]?.${guardName}==="function"){const liuLianRequest=$5;return await arguments[2].${guardName}($3,$4,liuLianRequest,()=>{$1;$2($3,$4,liuLianRequest)})?[!0,void 0]:[!1,"${declined}"]}$&`
        }
    },
    {
        find: 'location:"fetchSources"',
        replacement: {
            // Expose the exact same source enumerator as the picker, retaining its native
            // enumeration flags, camera availability checks and localized screen labels.
            match: /(\i\.d\(\i,\{default:\(\)=>\i)(\}\);)(?=.+?async function (\i)\(\i\)\{[^{}]{0,30}\{width:\i,height:\i,types:.{0,250}?location:"fetchSources")/,
            replace: `$1,${sourcesExport}:()=>$3$2`
        }
    }
];

interface Source {
    id: string;
    name: string;
    url: string;
    icon?: string;
}

type EnumerateSources = (options: { width: number; height: number; types: Lease["kind"][]; }) => Promise<{
    cameraSources: Source[];
    screenSources: Source[];
    windowSources: Source[];
}>;

interface NativeRequest {
    sourceId?: string;
    sourceName?: string;
    pid?: number;
    audioSourceId?: string;
    sound?: boolean;
}

type StartWithSource = (
    source: Source,
    options: { audioSourceId?: string; },
    hooks: { [guardName]: (guildId: string, channelId: string, request: NativeRequest, start: () => void) => Promise<boolean>; }
) => Promise<[boolean, string?]>;

function unique<T>(values: T[], message: string): T {
    if (values.length !== 1) throw new Error(message);
    return values[0];
}

function findPickerExports(): { [sourcesExport]: EnumerateSources; } | undefined {
    const modules = [...new Set(findAll(m => typeof m?.[sourcesExport] === "function", { topLevelOnly: true }))];
    if (modules.length > 1) throw new Error("Ambiguous Discord Go Live picker");
    return modules[0];
}

async function getPickerEnumerator(): Promise<EnumerateSources> {
    const loaded = findPickerExports();
    if (loaded) return loaded[sourcesExport];
    // Load the application's lazy Go Live modal without opening it or invoking its click handler.
    await extractAndLoadChunks(
        [/sourcePID:\(0,\i\.\i\)\(\)\?\i\?\.pid:void 0,selectSource:null!=/],
        /Promise\.all\(\[((?:\i\.e\(\d+\),?)+)\]\)\.then\(\i\.bind\(\i,(\d+)\)\);return \i=>\(0,\i\.jsx\)\(\i,\{\.\.\.\i,sourcePID:\(0,\i\.\i\)/
    );
    const picker = findPickerExports();
    if (!picker) throw new Error("Unsupported Discord Go Live picker");
    return picker[sourcesExport];
}

const windowsCameraId = (id?: string | null) => id?.toLowerCase().replace(/^@device:pnp:/, "");

function cameraSourceId(lease: Lease): string {
    const moniker = windowsCameraId(lease.sourceId.slice("camera:".length));
    const path = windowsCameraId(lease.cameraDevicePath);
    const devices = Object.values(MediaEngineStore.getVideoDevices());
    const device = unique(devices.filter(device => {
        if (device.disabled || !device.id) return false;
        // Discord's Windows media engine normally exposes the native GUID/path as id or
        // originalId. DirectShow's PnP moniker may add an @device:pnp: wrapper. Never match
        // a name alone (e.g. two identical cameras, default-device aliases or virtual filters).
        const original = windowsCameraId((device as typeof device & { originalId?: string; }).originalId);
        const current = windowsCameraId(device.id);
        return [original, current].some(native => !!native && (native === moniker || native === path));
    }), "Configured camera is missing or ambiguous in Discord");
    if (device.name !== lease.label) throw new Error("Configured camera name changed");
    return `camera:${device.id}`;
}

function windowIdentity(lease: Lease) {
    const match = /^window:([1-9]\d{0,9}):([1-9]\d{0,18}):([1-9]\d{0,19})$/.exec(lease.sourceId);
    if (!match) throw new Error("Invalid ToolBox window identity");
    const pid = Number(match[1]);
    const id = `window:${match[3]}`;
    // ToolBox revalidates the process start time in the lease; Discord independently resolves
    // the source's current owner PID from the HWND before we hand it back to Go Live.
    // Discord also exports a facade with getPidFromDesktopSource. Match the underlying
    // native adapter, not both objects, before enforcing an unambiguous lookup.
    const native = unique([...new Set(findAll(m => typeof m?.getPidFromDesktopSource === "function"
        && typeof m?.getDiscordUtils === "function"))],
    "Discord cannot verify the capture window's process");
    return {
        ids: [id, `${id}:0`, `${id}:1`],
        assertOwner(sourceId: string) {
            if (native.getPidFromDesktopSource(sourceId) !== pid) throw new Error("Capture window owner changed");
        }
    };
}

export function getConnectedVoiceState(lease: Lease) {
    if (UserStore?.getCurrentUser()?.id !== lease.userId
        || SelectedChannelStore?.getVoiceChannelId() !== lease.channelId
        || !matchesRtcConnection(lease, RTCConnectionStore)) return;

    const voice = VoiceStateStore?.getVoiceStateForChannel(lease.channelId, lease.userId);
    if (voice?.userId === lease.userId && voice.channelId === lease.channelId) return voice;
}

function assertContext(lease: Lease) {
    const channel = ChannelStore?.getChannel(lease.channelId);
    const voice = getConnectedVoiceState(lease);
    if (!channel?.isGuildVoice() || channel.getGuildId() !== lease.guildId || !voice) {
        throw new Error("Discord is not connected to the requested voice channel as the paired user");
    }
    if (typeof PermissionsBits.STREAM !== "bigint" || !PermissionStore?.can(PermissionsBits.STREAM, channel)) {
        throw new Error("Discord does not allow Go Live in the requested voice channel");
    }
    if (!ApplicationStreamingStore || !MediaEngineStore) throw new Error("Discord Go Live state is unavailable");
    if (voice.selfStream || voice.stream
        || ApplicationStreamingStore.getCurrentUserActiveStream() != null
        || ApplicationStreamingStore.getAllActiveStreams().some(stream => stream.ownerId === lease.userId)
        || ApplicationStreamingStore.getAllApplicationStreams().some(stream => stream.ownerId === lease.userId)
        || MediaEngineStore.getGoLiveSource() != null) {
        throw new Error("Discord already has a Go Live session for the paired user");
    }
    if (lease.kind !== "camera" && MediaEngineStore.getUseSystemScreensharePicker() !== false) {
        throw new Error("Discord is configured to require its system screen sharing picker");
    }
}

export async function startShare(lease: Lease, stillValid: () => Promise<boolean>): Promise<void> {
    if (window.DiscordNative?.process?.platform !== "win32") throw new Error("Go Live automation requires Discord Desktop on Windows");
    let closed = false;
    const deadline = Date.now() + 10_000; // The same five-second lease may renew while the picker loads.
    function assertOpen() {
        if (closed || Date.now() >= deadline) throw new Error("ToolBox sharing request expired");
    }

    async function attempt() {
        assertOpen();
        assertContext(lease);
        if (!await stillValid()) throw new Error("ToolBox sharing request changed");
        assertOpen();
        const enumerate = await getPickerEnumerator();
        const launch: StartWithSource = unique([...new Set(findAll(filters.byCode(`"${declined}"`)))],
            "Unsupported Discord Go Live launch action");
        const windowSource = lease.kind === "window" ? windowIdentity(lease) : undefined;

        async function selectSource(): Promise<Source> {
            assertOpen();
            const { cameraSources, screenSources, windowSources } = await enumerate({ width: 16, height: 9, types: [lease.kind] });
            assertOpen();
            if (windowSource) {
                const source = unique(windowSources.filter(s => windowSource.ids.includes(s.id)), "Configured capture window is missing or ambiguous");
                if (source.name !== lease.label) throw new Error("Capture window title changed");
                windowSource.assertOwner(source.id);
                return source;
            }
            if (lease.kind === "camera") {
                const id = cameraSourceId(lease);
                return unique(cameraSources.filter(s => s.id === id && s.name === lease.label), "Configured camera not offered by Discord");
            }
            // Discord's Windows media engine uses screen-handle:<decimal HMONITOR>.
            // https://github.com/jimman0I/soundshareSource.desktop/blob/main/FINDINGS.md#3-soundshareid-is-the-capture-target
            // Screen N is presentation text, never a cross-application identity.
            if (!lease.screenHandle || !/^[1-9]\d{0,19}$/.test(lease.screenHandle)) throw new Error("No verified ToolBox monitor identity");
            const id = `screen-handle:${lease.screenHandle}`;
            return unique(screenSources.filter(s => s.id === id), "Configured monitor not offered by Discord");
        }

        const source = await selectSource();
        if (!await stillValid()) throw new Error("ToolBox sharing request changed");
        assertOpen();
        assertContext(lease);
        const audioSourceId = lease.kind === "camera" ? MediaEngineStore.getInputDeviceId() : undefined;
        if (lease.kind === "camera" && typeof audioSourceId !== "string") throw new Error("Discord cannot start camera Go Live");
        let started = false;
        const [accepted, reason] = await launch(source, { audioSourceId }, {
            async [guardName](guildId, channelId, request, nativeStart) {
                if (started || guildId !== lease.guildId || channelId !== lease.channelId
                    || request.sourceId !== source.id || request.sourceName !== source.name || request.pid != null
                    || request.audioSourceId !== audioSourceId) {
                    return false;
                }
                // A desktop source can disappear during Discord's asynchronous permission
                // check. Resolve it from the live picker again, then re-read the lease.
                if (lease.kind !== "camera") {
                    const current = await selectSource();
                    if (current.id !== source.id || current.name !== source.name) return false;
                }
                if (!await stillValid()) throw new Error("ToolBox sharing request changed");
                assertOpen();
                assertContext(lease);
                if (windowSource) windowSource.assertOwner(source.id);
                if (lease.kind === "camera" && (cameraSourceId(lease) !== source.id || MediaEngineStore.getInputDeviceId() !== audioSourceId)) return false;
                if (!FluxDispatcher || FluxDispatcher.isDispatching()) return false;
                // Discord requires an input device ID for its camera capture branch. The lease
                // authorizes video, not microphone audio; mute this capture, not the user's call.
                if (lease.kind === "camera") request.sound = false;
                // The patched helper gives us its unchanged synchronous native launch.
                // Do not return a permit for another turn of the event loop to consume.
                nativeStart();
                started = true;
                return true;
            }
        });
        if (!accepted || !started) throw new Error(`Discord did not start the configured Go Live source${reason ? `: ${reason}` : ""}`);
    }

    const timeout = Promise.withResolvers<never>();
    const timer = window.setTimeout(() => timeout.reject(new Error("Discord Go Live attempt expired")), Math.max(0, deadline - Date.now()));
    try {
        await Promise.race([timeout.promise, attempt()]);
    } finally {
        closed = true;
        clearTimeout(timer);
    }
}
