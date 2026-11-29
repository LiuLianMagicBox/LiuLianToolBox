import type { IpcMainInvokeEvent } from "electron";
import { readFile } from "node:fs/promises";
import { join } from "node:path";

import { type Lease, validLease } from "./lease";

// No renderer-supplied path, network endpoint or access to ToolBox settings/credentials.
export async function currentLease(_: IpcMainInvokeEvent): Promise<Lease | null> {
    const root = process.env.LOCALAPPDATA;
    if (process.platform !== "win32" || !root) return null;
    try {
        const value: unknown = JSON.parse(await readFile(join(root, "LiuLianToolBox", "vencord-share.json"), "utf8"));
        return validLease(value, Date.now()) ? value : null;
    } catch (error) {
        if ((error as NodeJS.ErrnoException).code === "ENOENT" || error instanceof SyntaxError) return null;
        throw error;
    }
}
