import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { runInNewContext } from 'node:vm';

const html = readFileSync(new URL('../src/Gua.Playtest.Planners.Live/peer.html', import.meta.url), 'utf8');
const script = html.match(/<script>([\s\S]*?)<\/script>/)[1];

// Exercise the shipped handler with an explicitly suspended browser operation.
// The fake sender and canvas never open a socket or capture a device.
for (const pause of ['decode', 'stats', 'replace', 'poll']) {
    test(`stop during ${pause} prevents resuming an old viewport`, async () => {
        const paused = Promise.withResolvers();
        const resume = Promise.withResolvers();
        const block = async stage => {
            if (stage !== pause) return;
            paused.resolve();
            await resume.promise;
        };
        let socket, frames = 0, timers = 0, active = 0, sent = 0, decoded = 0, stats = 0, refresh;
        const sender = {
            async getStats() {
                await block(stats++ ? 'poll' : 'stats');
                return [{ type: 'outbound-rtp', kind: 'video', framesEncoded: stats * 2, bytesSent: stats * 100 }];
            },
            replaceTrack: () => block('replace')
        };
        const canvas = {
            getContext: () => ({ drawImage() {} }),
            toDataURL: () => 'data:image/jpeg;base64,/9j/mock',
            captureStream() {
                active++;
                let live = true;
                return { getVideoTracks: () => [{
                    requestFrame() { frames++; },
                    stop() { if (live) active--; live = false; }
                }] };
            }
        };
        runInNewContext(script, {
            location: { host: 'localhost', hash: '#nonce' }, history: { replaceState() {} },
            document: { createElement: () => canvas }, window: { close() {} },
            WebSocket: class {
                constructor() { socket = this; }
                send() { sent++; }
                close() {}
            },
            AudioContext: class {
                createMediaStreamDestination() { return { stream: { getAudioTracks: () => [{}], getTracks: () => [] } }; }
                createConstantSource() { return { offset: {}, connect() {}, start() {} }; }
                close() {}
            },
            RTCPeerConnection: class {
                createDataChannel() { return {}; }
                addTrack() {}
                addTransceiver() { return { sender }; }
                close() {}
            },
            async createImageBitmap() {
                await block('decode');
                decoded++;
                return { width: 1, height: 1, close() { decoded--; } };
            },
            setInterval(callback) { timers++; refresh = callback; return 1; },
            clearInterval(id) { if (id && timers) timers--; },
            setTimeout(callback) { queueMicrotask(callback); }
        });

        const work = socket.onmessage({ data: {} });
        await paused.promise;
        const beforeStop = frames;
        await socket.onmessage({ data: 'stop' });
        resume.resolve();
        await work;
        assert.equal(frames, beforeStop, 'a cancelled image was transmitted');
        assert.equal(sent, 0, 'a cancelled sample reached the Runner');
        refresh?.(); // A previously queued interval callback may still run.
        await socket.onmessage({ data: {} });
        assert.equal(frames, beforeStop, 'video restarted after a terminal stop');
        assert.equal(active, 0, 'video track survived cancellation');
        assert.equal(timers, 0, 'refresh timer survived cancellation');
        assert.equal(decoded, 0, 'bitmap was not disposed');
    });
}
