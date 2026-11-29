import assert from "node:assert/strict";
import test from "node:test";
import { matchesRtcConnection, sameRequest, validLease } from "../../integrations/vencord/liuLianAutoShare/lease.ts";

const now = 100_000;
const camera = { session: "ebfab83e-eefb-42a0-bf76-c626a92a3930", expiresAt: now + 10_000,
    userId: "11", guildId: "22", channelId: "33", kind: "camera", sourceId: "camera:usb-device-A", label: "USB Camera" };

test("an expired, future-dated or incomplete request cannot start a stream", () => {
    assert.equal(validLease(camera, now), true);
    for (const changes of [{ expiresAt: now }, { expiresAt: now + 60_001 }, { userId: null },
        { channelId: "" }, { sourceId: "screen:1" }, { session: "" }, { label: " " }]) {
        assert.equal(validLease({ ...camera, ...changes }, now), false);
    }
});

test("a renewed request is usable, but cannot switch room, camera or physical display during selection", () => {
    assert.equal(sameRequest(camera, { ...camera, expiresAt: now + 20_000 }), true);
    assert.equal(sameRequest(camera, null), false);
    assert.equal(sameRequest(camera, { ...camera, channelId: "44" }), false);
    assert.equal(sameRequest(camera, { ...camera, sourceId: "camera:usb-device-B" }), false);
    const screen = { ...camera, kind: "screen", sourceId: "screen:display-A", label: "Display A" };
    assert.equal(validLease(screen, now), false);
    const bound = { ...screen, screenHandle: "42" };
    assert.equal(validLease(bound, now), true);
    assert.equal(sameRequest(bound, { ...bound, screenHandle: "43" }), false);
});

test("an episode is not eligible while Discord is still connecting to the selected channel", () => {
    const connection = {
        isConnected: () => true,
        getChannelId: () => camera.channelId,
        getGuildId: () => camera.guildId
    };
    assert.equal(matchesRtcConnection(camera, undefined), false);
    assert.equal(matchesRtcConnection(camera, { ...connection, isConnected: () => false }), false);
    assert.equal(matchesRtcConnection(camera, { ...connection, getChannelId: () => "44" }), false);
    assert.equal(matchesRtcConnection(camera, { ...connection, getGuildId: () => "55" }), false);
    assert.equal(matchesRtcConnection(camera, connection), true);
});
