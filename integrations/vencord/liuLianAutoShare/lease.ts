export interface Lease {
    session: string;
    expiresAt: number;
    userId: string;
    guildId: string;
    channelId: string;
    kind: "camera" | "window" | "screen";
    sourceId: string;
    screenHandle?: string;
    cameraDevicePath?: string | null;
    label: string;
}

const uuid = /^[\da-f]{8}-[\da-f]{4}-[\da-f]{4}-[\da-f]{4}-[\da-f]{12}$/;
const snowflake = (id: unknown) => typeof id === "string" && /^[1-9]\d{0,19}$/.test(id);

export function validLease(value: unknown, now: number): value is Lease {
    if (!value || typeof value !== "object") return false;
    const l = value as Partial<Lease>;
    return typeof l.session === "string" && uuid.test(l.session)
        && typeof l.expiresAt === "number" && Number.isSafeInteger(l.expiresAt)
        && l.expiresAt > now && l.expiresAt <= now + 60_000
        && snowflake(l.userId) && snowflake(l.guildId) && snowflake(l.channelId)
        && (l.kind === "camera" || l.kind === "window" || l.kind === "screen")
        && (l.kind !== "screen" || (typeof l.screenHandle === "string" && /^[1-9]\d{0,19}$/.test(l.screenHandle)))
        && (l.cameraDevicePath == null || (l.kind === "camera" && typeof l.cameraDevicePath === "string" && l.cameraDevicePath.length > 0))
        && typeof l.sourceId === "string" && l.sourceId.startsWith(`${l.kind}:`) && l.sourceId.length > l.kind.length + 1
        && typeof l.label === "string" && l.label.trim().length > 0;
}

// Only the expiry may change when ToolBox renews an existing request.
export function sameRequest(a: Lease, b: Lease | null) {
    return b !== null && a.session === b.session && a.userId === b.userId && a.guildId === b.guildId
        && a.channelId === b.channelId && a.kind === b.kind && a.sourceId === b.sourceId && a.label === b.label
        && a.screenHandle === b.screenHandle && a.cameraDevicePath === b.cameraDevicePath;
}

export function matchesRtcConnection(lease: Lease, connection: {
    isConnected(): boolean;
    getChannelId(): string | undefined;
    getGuildId(): string | undefined;
} | undefined): boolean {
    return connection?.isConnected() === true
        && connection.getChannelId() === lease.channelId
        && connection.getGuildId() === lease.guildId;
}
